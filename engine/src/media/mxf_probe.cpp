#include "broadcast/media/mxf_probe.hpp"
#include "broadcast/core/logger.hpp"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <filesystem>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/dict.h>
}

namespace broadcast {

namespace {
std::string ToLowerExt(const std::filesystem::path& p) {
    std::string ext = p.extension().string();
    std::transform(ext.begin(), ext.end(), ext.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return ext;
}
} // namespace

ClipMetadata MxfProbe::ProbeFile(const std::string& path) {
    ClipMetadata meta;
    meta.file_path = path;
    auto fs_path = std::filesystem::u8path(path);
    auto u8name = fs_path.filename().u8string();
    meta.file_name = std::string(reinterpret_cast<const char*>(u8name.data()), u8name.size());

    std::error_code ec;
    if (std::filesystem::exists(fs_path, ec)) {
        meta.file_size_bytes = std::filesystem::file_size(fs_path, ec);
    }

    AVFormatContext* fmt_ctx = avformat_alloc_context();
    if (!fmt_ctx) {
        meta.error = "Failed to allocate AVFormatContext";
        return meta;
    }
    // Fast broadcast MXF header probe (2MB covers a 50Mbps XDCAM GOP without scanning full file)
    fmt_ctx->probesize = 2 * 1024 * 1024;
    fmt_ctx->max_analyze_duration = 500000; // 0.5 seconds

    int ret = avformat_open_input(&fmt_ctx, path.c_str(), nullptr, nullptr);
    if (ret < 0 || !fmt_ctx) {
        meta.error = "Failed to open media file";
        return meta;
    }

    if (avformat_find_stream_info(fmt_ctx, nullptr) < 0) {
        avformat_close_input(&fmt_ctx);
        meta.error = "Failed to inspect stream info";
        return meta;
    }

    if (fmt_ctx->iformat && fmt_ctx->iformat->name) {
        meta.container_format = fmt_ctx->iformat->name;
    }

    int video_idx = -1;
    for (unsigned i = 0; i < fmt_ctx->nb_streams; ++i) {
        AVStream* st = fmt_ctx->streams[i];
        if (!st || !st->codecpar) continue;
        if (st->codecpar->codec_type == AVMEDIA_TYPE_VIDEO && video_idx < 0) {
            video_idx = static_cast<int>(i);
            meta.width = st->codecpar->width;
            meta.height = st->codecpar->height;
            const AVCodecDescriptor* desc = avcodec_descriptor_get(st->codecpar->codec_id);
            meta.video_codec = desc ? desc->name : "unknown";
            meta.interlaced = (st->codecpar->field_order == AV_FIELD_TT ||
                               st->codecpar->field_order == AV_FIELD_BB ||
                               st->codecpar->field_order == AV_FIELD_TB ||
                               st->codecpar->field_order == AV_FIELD_BT);

            AVRational fr = av_guess_frame_rate(fmt_ctx, st, nullptr);
            if (fr.num > 0 && fr.den > 0) {
                meta.fps_num = fr.num;
                meta.fps_den = fr.den;
            } else {
                meta.fps_num = 25;
                meta.fps_den = 1;
            }

            if (st->nb_frames > 0) {
                meta.duration_frames = st->nb_frames;
                meta.duration_seconds = static_cast<double>(st->nb_frames) * meta.fps_den / meta.fps_num;
            } else if (st->duration > 0 && st->time_base.den > 0) {
                meta.duration_seconds = static_cast<double>(st->duration) * av_q2d(st->time_base);
                meta.duration_frames = static_cast<int64_t>(std::llround(meta.duration_seconds * meta.fps_num / meta.fps_den));
            } else if (fmt_ctx->duration > 0) {
                meta.duration_seconds = static_cast<double>(fmt_ctx->duration) / AV_TIME_BASE;
                meta.duration_frames = static_cast<int64_t>(std::llround(meta.duration_seconds * meta.fps_num / meta.fps_den));
            }

            if (AVDictionaryEntry* tc = av_dict_get(st->metadata, "timecode", nullptr, 0)) {
                Timecode::TryParse(tc->value, meta.start_timecode, meta.fps_num / std::max(1, meta.fps_den));
            }
        } else if (st->codecpar->codec_type == AVMEDIA_TYPE_AUDIO) {
            meta.audio_streams++;
            meta.total_audio_channels += st->codecpar->ch_layout.nb_channels;
            if (meta.audio_sample_rate == 0) {
                meta.audio_sample_rate = st->codecpar->sample_rate;
            }
        }
    }

    if (meta.start_timecode.ToFrameCount() == 0) {
        if (AVDictionaryEntry* tc = av_dict_get(fmt_ctx->metadata, "timecode", nullptr, 0)) {
            Timecode::TryParse(tc->value, meta.start_timecode, meta.fps_num / std::max(1, meta.fps_den));
        }
    }

    avformat_close_input(&fmt_ctx);

    if (video_idx < 0) {
        meta.error = "No video stream found";
        return meta;
    }

    meta.valid = true;

    // Broadcast compliance check for 1080i50 MXF OP1a
    bool is_mxf = meta.container_format.find("mxf") != std::string::npos;
    bool is_1080 = (meta.width == 1920 && meta.height == 1080);
    double fps = static_cast<double>(meta.fps_num) / std::max(1, meta.fps_den);
    bool is_25 = std::abs(fps - 25.0) < 0.05;
    bool is_48k = (meta.audio_sample_rate == 0 || meta.audio_sample_rate == 48000);

    if (is_mxf && is_1080 && is_25 && is_48k) {
        meta.broadcast_compliant = true;
        meta.compliance_note = "OK (1080i50 MXF Broadcast)";
    } else {
        meta.broadcast_compliant = false;
        std::string note = "Auto-conform: ";
        if (!is_mxf) note += "non-MXF ";
        if (!is_1080) note += std::to_string(meta.width) + "x" + std::to_string(meta.height) + " ";
        if (!is_25) note += "fps!=" + std::to_string(static_cast<int>(fps)) + " ";
        if (!is_48k) note += "audio!=" + std::to_string(meta.audio_sample_rate) + "Hz ";
        meta.compliance_note = note;
    }

    return meta;
}

std::vector<ClipMetadata> MxfProbe::ScanDirectory(const std::string& dir_path, bool mxf_only) {
    std::vector<ClipMetadata> clips;
    std::error_code ec;
    if (!std::filesystem::exists(dir_path, ec) || !std::filesystem::is_directory(dir_path, ec)) {
        BC_LOG_WARN("MxfProbe", "Clips directory not accessible: " + dir_path);
        return clips;
    }

    std::vector<std::filesystem::path> files;
    for (const auto& entry : std::filesystem::directory_iterator(dir_path, ec)) {
        if (!entry.is_regular_file(ec)) continue;
        std::string ext = ToLowerExt(entry.path());
        if (mxf_only) {
            if (ext != ".mxf") continue;
        } else {
            if (ext != ".mxf" && ext != ".mov" && ext != ".mp4" && ext != ".ts") continue;
        }
        files.push_back(entry.path());
    }

    std::sort(files.begin(), files.end());
    clips.reserve(files.size());
    for (const auto& f : files) {
        clips.push_back(ProbeFile(f.string()));
    }
    return clips;
}

} // namespace broadcast
