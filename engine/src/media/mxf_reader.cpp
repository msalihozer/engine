#include "broadcast/media/mxf_reader.hpp"
#include "broadcast/core/audio_meter.hpp"
#include "broadcast/core/logger.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/channel_layout.h>
#include <libavutil/imgutils.h>
#include <libavutil/opt.h>
#include <libswresample/swresample.h>
#include <libswscale/swscale.h>
}

namespace broadcast {

MxfReader::MxfReader() = default;

MxfReader::~MxfReader() {
    Close();
}

void MxfReader::Close() {
    for (auto& t : audio_tracks_) {
        if (t.swr_ctx) swr_free(&t.swr_ctx);
        if (t.codec_ctx) avcodec_free_context(&t.codec_ctx);
        t.fifo.clear();
    }
    audio_tracks_.clear();

    if (sws_ctx_) {
        sws_freeContext(sws_ctx_);
        sws_ctx_ = nullptr;
    }
    if (video_ctx_) avcodec_free_context(&video_ctx_);
    if (fmt_ctx_) avformat_close_input(&fmt_ctx_);
    if (video_frame_) av_frame_free(&video_frame_);
    if (audio_frame_) av_frame_free(&audio_frame_);
    if (packet_) av_packet_free(&packet_);

    video_stream_idx_ = -1;
    total_frames_ = 0;
    current_frame_ = 0;
    flushing_ = false;
    eof_reached_ = false;
    file_path_.clear();
}

bool MxfReader::Open(const std::string& path, const VideoFormatSpec& target_format, std::string* error_out) {
    Close();
    file_path_ = path;
    target_format_ = target_format;

    int ret = avformat_open_input(&fmt_ctx_, path.c_str(), nullptr, nullptr);
    if (ret < 0 || !fmt_ctx_) {
        if (error_out) *error_out = "avformat_open_input failed for: " + path;
        return false;
    }

    if (avformat_find_stream_info(fmt_ctx_, nullptr) < 0) {
        if (error_out) *error_out = "avformat_find_stream_info failed for: " + path;
        Close();
        return false;
    }

    // Locate video stream and all audio streams (XDCAM HD422 commonly has 8 mono PCM streams)
    for (unsigned i = 0; i < fmt_ctx_->nb_streams; ++i) {
        AVStream* st = fmt_ctx_->streams[i];
        if (!st || !st->codecpar) continue;

        if (st->codecpar->codec_type == AVMEDIA_TYPE_VIDEO && video_stream_idx_ < 0) {
            video_stream_idx_ = static_cast<int>(i);
            const AVCodec* dec = avcodec_find_decoder(st->codecpar->codec_id);
            if (!dec) {
                if (error_out) *error_out = "Video decoder not found";
                Close();
                return false;
            }
            video_ctx_ = avcodec_alloc_context3(dec);
            avcodec_parameters_to_context(video_ctx_, st->codecpar);
            video_ctx_->thread_count = 4;
            video_ctx_->thread_type = FF_THREAD_FRAME | FF_THREAD_SLICE;
            if (avcodec_open2(video_ctx_, dec, nullptr) < 0) {
                if (error_out) *error_out = "Failed to open video decoder";
                Close();
                return false;
            }

            if (st->nb_frames > 0) {
                total_frames_ = st->nb_frames;
            } else if (st->duration > 0 && st->time_base.den > 0) {
                double sec = static_cast<double>(st->duration) * av_q2d(st->time_base);
                total_frames_ = static_cast<int64_t>(std::llround(sec * target_format_.fps_num / target_format_.fps_den));
            } else if (fmt_ctx_->duration > 0) {
                double sec = static_cast<double>(fmt_ctx_->duration) / AV_TIME_BASE;
                total_frames_ = static_cast<int64_t>(std::llround(sec * target_format_.fps_num / target_format_.fps_den));
            }

            if (AVDictionaryEntry* tc = av_dict_get(st->metadata, "timecode", nullptr, 0)) {
                Timecode::TryParse(tc->value, start_tc_, target_format_.fps_num / std::max(1, target_format_.fps_den));
            }
        } else if (st->codecpar->codec_type == AVMEDIA_TYPE_AUDIO) {
            const AVCodec* adec = avcodec_find_decoder(st->codecpar->codec_id);
            if (!adec) continue;
            AudioTrack track;
            track.stream_index = static_cast<int>(i);
            track.codec_ctx = avcodec_alloc_context3(adec);
            avcodec_parameters_to_context(track.codec_ctx, st->codecpar);
            if (avcodec_open2(track.codec_ctx, adec, nullptr) < 0) {
                avcodec_free_context(&track.codec_ctx);
                continue;
            }

            track.out_channels = std::max(1, track.codec_ctx->ch_layout.nb_channels);
            AVChannelLayout out_layout{};
            av_channel_layout_default(&out_layout, track.out_channels);

            SwrContext* swr = nullptr;
            int sret = swr_alloc_set_opts2(
                &swr,
                &out_layout,
                AV_SAMPLE_FMT_S32,
                target_format_.audio_sample_rate,
                &track.codec_ctx->ch_layout,
                track.codec_ctx->sample_fmt,
                track.codec_ctx->sample_rate,
                0,
                nullptr);
            av_channel_layout_uninit(&out_layout);
            if (sret < 0 || !swr || swr_init(swr) < 0) {
                if (swr) swr_free(&swr);
                avcodec_free_context(&track.codec_ctx);
                continue;
            }
            track.swr_ctx = swr;
            audio_tracks_.push_back(std::move(track));
        }
    }

    if (video_stream_idx_ < 0 || !video_ctx_) {
        if (error_out) *error_out = "No video stream found in: " + path;
        Close();
        return false;
    }

    if (start_tc_.ToFrameCount() == 0) {
        if (AVDictionaryEntry* tc = av_dict_get(fmt_ctx_->metadata, "timecode", nullptr, 0)) {
            Timecode::TryParse(tc->value, start_tc_, target_format_.fps_num / std::max(1, target_format_.fps_den));
        }
    }

    video_frame_ = av_frame_alloc();
    audio_frame_ = av_frame_alloc();
    packet_ = av_packet_alloc();
    current_frame_ = 0;
    flushing_ = false;
    eof_reached_ = false;
    return true;
}

bool MxfReader::SeekToFrame(int64_t frame_index) {
    if (!fmt_ctx_ || video_stream_idx_ < 0) return false;
    if (frame_index < 0) frame_index = 0;

    AVStream* vst = fmt_ctx_->streams[video_stream_idx_];
    double sec = static_cast<double>(frame_index) * target_format_.fps_den / target_format_.fps_num;
    int64_t ts = static_cast<int64_t>(sec / av_q2d(vst->time_base));
    if (vst->start_time != AV_NOPTS_VALUE) {
        ts += vst->start_time;
    }

    if (av_seek_frame(fmt_ctx_, video_stream_idx_, ts, AVSEEK_FLAG_BACKWARD) < 0) {
        return false;
    }

    avcodec_flush_buffers(video_ctx_);
    for (auto& t : audio_tracks_) {
        avcodec_flush_buffers(t.codec_ctx);
        t.fifo.clear();
    }
    flushing_ = false;
    eof_reached_ = false;

    if (frame_index == 0) {
        current_frame_ = 0;
        return true;
    }

    // Frame-accurate step from previous keyframe to exact target frame
    int64_t estimated_frame = -1;
    while (true) {
        bool eof = false;
        if (!DecodeUntilOneVideoFrame(&eof)) {
            current_frame_ = frame_index;
            return !eof;
        }
        int64_t pts = video_frame_->best_effort_timestamp;
        if (pts != AV_NOPTS_VALUE) {
            int64_t rel = (vst->start_time != AV_NOPTS_VALUE) ? (pts - vst->start_time) : pts;
            double fsec = static_cast<double>(rel) * av_q2d(vst->time_base);
            estimated_frame = static_cast<int64_t>(std::llround(fsec * target_format_.fps_num / target_format_.fps_den));
        } else {
            estimated_frame++;
        }

        // Trim audio FIFO to stay aligned during preroll stepping
        for (auto& t : audio_tracks_) {
            size_t samples_to_drop = static_cast<size_t>(target_format_.samples_per_frame) * static_cast<size_t>(t.out_channels);
            while (samples_to_drop > 0 && !t.fifo.empty()) {
                t.fifo.pop_front();
                --samples_to_drop;
            }
        }

        if (estimated_frame + 1 >= frame_index) {
            current_frame_ = frame_index;
            return true;
        }
    }
}

void MxfReader::ProcessAudioPacket(AudioTrack& track, AVPacket* pkt) {
    if (avcodec_send_packet(track.codec_ctx, pkt) < 0) return;
    while (avcodec_receive_frame(track.codec_ctx, audio_frame_) == 0) {
        int out_samples = av_rescale_rnd(
            swr_get_delay(track.swr_ctx, track.codec_ctx->sample_rate) + audio_frame_->nb_samples,
            target_format_.audio_sample_rate,
            track.codec_ctx->sample_rate,
            AV_ROUND_UP);
        if (out_samples <= 0) continue;

        std::vector<int32_t> tmp(static_cast<size_t>(out_samples) * static_cast<size_t>(track.out_channels));
        uint8_t* out_planes[1] = { reinterpret_cast<uint8_t*>(tmp.data()) };
        int converted = swr_convert(
            track.swr_ctx,
            out_planes,
            out_samples,
            const_cast<const uint8_t**>(audio_frame_->extended_data),
            audio_frame_->nb_samples);
        if (converted > 0) {
            const size_t total_vals = static_cast<size_t>(converted) * static_cast<size_t>(track.out_channels);
            for (size_t i = 0; i < total_vals; ++i) {
                track.fifo.push_back(tmp[i]);
            }
        }
        av_frame_unref(audio_frame_);
    }
}

bool MxfReader::DecodeUntilOneVideoFrame(bool* eof_out) {
    if (eof_reached_) {
        if (eof_out) *eof_out = true;
        return false;
    }

    while (true) {
        int r = avcodec_receive_frame(video_ctx_, video_frame_);
        if (r == 0) {
            return true;
        }
        if (r == AVERROR_EOF) {
            eof_reached_ = true;
            if (eof_out) *eof_out = true;
            return false;
        }
        if (r != AVERROR(EAGAIN)) {
            return false;
        }

        if (flushing_) {
            eof_reached_ = true;
            if (eof_out) *eof_out = true;
            return false;
        }

        int read_ret = av_read_frame(fmt_ctx_, packet_);
        if (read_ret < 0) {
            flushing_ = true;
            avcodec_send_packet(video_ctx_, nullptr);
            continue;
        }

        if (packet_->stream_index == video_stream_idx_) {
            avcodec_send_packet(video_ctx_, packet_);
        } else {
            for (auto& track : audio_tracks_) {
                if (packet_->stream_index == track.stream_index) {
                    ProcessAudioPacket(track, packet_);
                    break;
                }
            }
        }
        av_packet_unref(packet_);
    }
}

void MxfReader::ConvertVideoToTarget(AVFrame* src_frame, MediaFrame& out_frame) {
    const AVPixelFormat dst_pix = AV_PIX_FMT_UYVY422;
    if (!sws_ctx_) {
        sws_ctx_ = sws_getContext(
            src_frame->width, src_frame->height, static_cast<AVPixelFormat>(src_frame->format),
            target_format_.width, target_format_.height, dst_pix,
            SWS_BILINEAR, nullptr, nullptr, nullptr);
        if (sws_ctx_) {
            const int* coeff = sws_getCoefficients(SWS_CS_ITU709);
            sws_setColorspaceDetails(sws_ctx_, coeff, 0, coeff, 0, 0, 1 << 16, 1 << 16);
        }
    }
    if (!sws_ctx_) {
        out_frame.ClearToBlackAndSilence();
        return;
    }

    uint8_t* dst_data[4] = { out_frame.video_data.data(), nullptr, nullptr, nullptr };
    int dst_linesize[4] = { static_cast<int>(target_format_.video_line_stride()), 0, 0, 0 };

    sws_scale(sws_ctx_, src_frame->data, src_frame->linesize, 0, src_frame->height, dst_data, dst_linesize);
}

void MxfReader::FillFrameAudio(MediaFrame& out_frame) {
    const int target_ch = target_format_.audio_channels;
    const int samples = target_format_.samples_per_frame;
    out_frame.audio_samples = samples;
    std::memset(out_frame.audio_data.data(), 0, out_frame.audio_data.size() * sizeof(int32_t));

    if (audio_tracks_.empty()) return;

    // Map all MXF audio streams sequentially across output channels (0..target_ch-1).
    // Works for both 8x mono streams (XDCAM HD422 OP1a) and 1x stereo/8ch stream.
    int dst_ch_offset = 0;
    for (auto& track : audio_tracks_) {
        if (dst_ch_offset >= target_ch) break;
        const int src_ch = track.out_channels;
        const int copy_ch = std::min(src_ch, target_ch - dst_ch_offset);

        for (int s = 0; s < samples; ++s) {
            if (track.fifo.size() < static_cast<size_t>(src_ch)) break;
            int32_t* dst_row = out_frame.audio_data.data() + static_cast<size_t>(s) * static_cast<size_t>(target_ch);
            for (int c = 0; c < src_ch; ++c) {
                int32_t sample = track.fifo.front();
                track.fifo.pop_front();
                if (c < copy_ch) {
                    dst_row[dst_ch_offset + c] = sample;
                }
            }
        }
        dst_ch_offset += copy_ch;
    }
}

bool MxfReader::ReadNextFrame(MediaFrame& out_frame, bool* eof_out) {
    if (!IsOpen()) return false;
    if (eof_out) *eof_out = false;

    if (!DecodeUntilOneVideoFrame(eof_out)) {
        return false;
    }

    ConvertVideoToTarget(video_frame_, out_frame);
    av_frame_unref(video_frame_);

    // Ensure audio FIFOs have enough buffered samples for this video frame
    while (!flushing_ && !audio_tracks_.empty()) {
        bool need_more = false;
        for (const auto& t : audio_tracks_) {
            if (t.fifo.size() < static_cast<size_t>(target_format_.samples_per_frame) * static_cast<size_t>(t.out_channels)) {
                need_more = true;
                break;
            }
        }
        if (!need_more) break;

        int read_ret = av_read_frame(fmt_ctx_, packet_);
        if (read_ret < 0) {
            flushing_ = true;
            avcodec_send_packet(video_ctx_, nullptr);
            break;
        }
        if (packet_->stream_index == video_stream_idx_) {
            avcodec_send_packet(video_ctx_, packet_);
            av_packet_unref(packet_);
            break; // Avoid over-buffering video packets
        } else {
            for (auto& track : audio_tracks_) {
                if (packet_->stream_index == track.stream_index) {
                    ProcessAudioPacket(track, packet_);
                    break;
                }
            }
            av_packet_unref(packet_);
        }
    }

    FillFrameAudio(out_frame);
    ComputeAudioPeakDbfs(out_frame);

    out_frame.source = FrameSource::FileClip;
    out_frame.frame_index = current_frame_;
    out_frame.timecode = Timecode::FromFrameCount(
        start_tc_.ToFrameCount() + current_frame_,
        target_format_.fps_num / std::max(1, target_format_.fps_den));

    current_frame_++;
    return true;
}

} // namespace broadcast
