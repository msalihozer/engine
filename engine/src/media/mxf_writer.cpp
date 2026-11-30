#include "broadcast/media/mxf_writer.hpp"
#include "broadcast/core/logger.hpp"

#include <chrono>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <filesystem>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/channel_layout.h>
#include <libavutil/dict.h>
#include <libavutil/opt.h>
#include <libswscale/swscale.h>
}

namespace broadcast {

MxfWriter::MxfWriter() = default;

MxfWriter::~MxfWriter() {
    Stop();
}

std::string MxfWriter::BuildSegmentFilename(int segment_index) const {
    auto now = std::chrono::system_clock::now();
    std::time_t tt = std::chrono::system_clock::to_time_t(now);
    std::tm tm_local{};
#ifdef _WIN32
    localtime_s(&tm_local, &tt);
#else
    localtime_r(&tt, &tm_local);
#endif
    char buf[64];
    std::snprintf(buf, sizeof(buf), "%04d%02d%02d_%02d%02d%02d_S%03d.mxf",
                  tm_local.tm_year + 1900, tm_local.tm_mon + 1, tm_local.tm_mday,
                  tm_local.tm_hour, tm_local.tm_min, tm_local.tm_sec, segment_index);
    std::filesystem::path p = std::filesystem::path(cfg_.output_directory) / (cfg_.file_prefix + "_" + buf);
    return p.string();
}

bool MxfWriter::Start(const MxfWriterConfig& cfg, std::string* error_out) {
    Stop();
    cfg_ = cfg;

    std::error_code ec;
    std::filesystem::create_directories(cfg_.output_directory, ec);
    if (ec) {
        if (error_out) *error_out = "Failed to create recordings directory: " + cfg_.output_directory;
        return false;
    }

    int fps = cfg_.format.fps_num / std::max(1, cfg_.format.fps_den);
    frames_per_segment_ = (cfg_.segment_minutes > 0) ? (static_cast<int64_t>(cfg_.segment_minutes) * 60LL * fps) : 0;
    segment_index_ = 1;

    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_ = IngestStatus{};
        status_.active = true;
        status_.source_name = cfg_.source_name;
    }

    stop_requested_.store(false, std::memory_order_release);
    active_.store(true, std::memory_order_release);

    worker_ = std::thread(&MxfWriter::WorkerLoop, this);
    BC_LOG_INFO("MxfWriter", "Ingest started (profile=XDCAM HD422 50Mbps OP1a, source=" + cfg_.source_name +
                             ", dir=" + cfg_.output_directory + ")");
    return true;
}

void MxfWriter::Stop() {
    if (!active_.load(std::memory_order_acquire) && !worker_.joinable()) {
        return;
    }

    stop_requested_.store(true, std::memory_order_release);
    queue_cv_.notify_all();
    if (worker_.joinable()) {
        worker_.join();
    }
    active_.store(false, std::memory_order_release);

    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_.active = false;
        status_.queue_depth = 0;
    }
    BC_LOG_INFO("MxfWriter", "Ingest stopped cleanly.");
}

bool MxfWriter::PushFrame(const MediaFramePtr& frame) {
    if (!active_.load(std::memory_order_acquire) || !frame) return false;

    std::lock_guard<std::mutex> lock(queue_mutex_);
    if (queue_.size() >= kMaxQueueFrames) {
        std::lock_guard<std::mutex> sl(status_mutex_);
        status_.frames_dropped++;
        return false;
    }
    queue_.push_back(frame);
    {
        std::lock_guard<std::mutex> sl(status_mutex_);
        status_.queue_depth = queue_.size();
    }
    queue_cv_.notify_one();
    return true;
}

IngestStatus MxfWriter::GetStatus() const {
    std::lock_guard<std::mutex> lock(status_mutex_);
    return status_;
}

bool MxfWriter::OpenSegment(const Timecode& start_tc, std::string* error_out) {
    CloseSegment();
    std::string out_path = BuildSegmentFilename(segment_index_);

    int ret = avformat_alloc_output_context2(&fmt_ctx_, nullptr, "mxf", out_path.c_str());
    if (ret < 0 || !fmt_ctx_) {
        if (error_out) *error_out = "avformat_alloc_output_context2(mxf) failed";
        return false;
    }

    // 1. Video Stream: XDCAM HD422 50Mbps (MPEG-2 4:2:2 Profile @ High Level, 1080i50)
    const AVCodec* vcodec = avcodec_find_encoder(AV_CODEC_ID_MPEG2VIDEO);
    if (!vcodec) {
        if (error_out) *error_out = "mpeg2video encoder not found";
        CloseSegment();
        return false;
    }

    video_stream_ = avformat_new_stream(fmt_ctx_, vcodec);
    video_ctx_ = avcodec_alloc_context3(vcodec);
    video_ctx_->codec_id = AV_CODEC_ID_MPEG2VIDEO;
    video_ctx_->width = cfg_.format.width;
    video_ctx_->height = cfg_.format.height;
    video_ctx_->pix_fmt = AV_PIX_FMT_YUV422P;
    video_ctx_->time_base = AVRational{cfg_.format.fps_den, cfg_.format.fps_num};
    video_ctx_->framerate = AVRational{cfg_.format.fps_num, cfg_.format.fps_den};
    video_ctx_->sample_aspect_ratio = AVRational{1, 1};
    video_ctx_->profile = AV_PROFILE_MPEG2_422;
    video_ctx_->level = 2; // High Level for 422P
    video_ctx_->bit_rate = cfg_.video_bitrate_bps;
    video_ctx_->rc_min_rate = cfg_.video_bitrate_bps;
    video_ctx_->rc_max_rate = cfg_.video_bitrate_bps;
    video_ctx_->rc_buffer_size = 17825792;
    video_ctx_->rc_initial_buffer_occupancy = 17825792;
    video_ctx_->gop_size = cfg_.gop_size;
    video_ctx_->max_b_frames = cfg_.b_frames;
    video_ctx_->color_primaries = AVCOL_PRI_BT709;
    video_ctx_->color_trc = AVCOL_TRC_BT709;
    video_ctx_->colorspace = AVCOL_SPC_BT709;
    video_ctx_->color_range = AVCOL_RANGE_MPEG;
    video_ctx_->thread_count = 4;

    if (cfg_.format.interlaced) {
        video_ctx_->flags |= AV_CODEC_FLAG_INTERLACED_DCT | AV_CODEC_FLAG_INTERLACED_ME;
    }
    video_ctx_->flags |= AV_CODEC_FLAG_CLOSED_GOP;
    if (fmt_ctx_->oformat->flags & AVFMT_GLOBALHEADER) {
        video_ctx_->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
    }

    AVDictionary* vopts = nullptr;
    av_dict_set(&vopts, "sc_threshold", "1000000000", 0);
    av_dict_set(&vopts, "non_linear_quant", "1", 0);
    av_dict_set(&vopts, "intra_vlc", "1", 0);
    av_dict_set(&vopts, "qmin", "1", 0);
    av_dict_set(&vopts, "qmax", "12", 0);
    av_dict_set(&vopts, "intra_dc_precision", "2", 0); // 10-bit DC precision (XDCAM HD422 RDD 9)

    if (avcodec_open2(video_ctx_, vcodec, &vopts) < 0) {
        av_dict_free(&vopts);
        if (error_out) *error_out = "Failed to open XDCAM HD422 mpeg2video encoder";
        CloseSegment();
        return false;
    }
    av_dict_free(&vopts);

    avcodec_parameters_from_context(video_stream_->codecpar, video_ctx_);
    video_stream_->time_base = video_ctx_->time_base;
    video_stream_->avg_frame_rate = video_ctx_->framerate;
    if (cfg_.format.interlaced) {
        video_stream_->codecpar->field_order = cfg_.format.top_field_first ? AV_FIELD_TT : AV_FIELD_BB;
    }

    // SMPTE 12M Timecode metadata
    std::string tc_str = start_tc.ToString();
    av_dict_set(&fmt_ctx_->metadata, "timecode", tc_str.c_str(), 0);
    av_dict_set(&video_stream_->metadata, "timecode", tc_str.c_str(), 0);

    // 2. Audio Streams: N x mono 24-bit 48kHz PCM (SMPTE RDD 9 / XDCAM HD422 broadcast standard)
    const AVCodec* acodec = avcodec_find_encoder(AV_CODEC_ID_PCM_S24LE);
    if (!acodec) {
        if (error_out) *error_out = "pcm_s24le encoder not found";
        CloseSegment();
        return false;
    }

    const int n_audio = std::clamp(cfg_.audio_channels, 2, kMaxAudioChannels);
    for (int ch = 0; ch < n_audio; ++ch) {
        AVStream* ast = avformat_new_stream(fmt_ctx_, acodec);
        AVCodecContext* actx = avcodec_alloc_context3(acodec);
        actx->codec_id = AV_CODEC_ID_PCM_S24LE;
        actx->sample_fmt = AV_SAMPLE_FMT_S32;
        actx->sample_rate = cfg_.format.audio_sample_rate;
        actx->bits_per_raw_sample = 24;
        av_channel_layout_default(&actx->ch_layout, 1);
        actx->time_base = AVRational{1, cfg_.format.audio_sample_rate};
        if (fmt_ctx_->oformat->flags & AVFMT_GLOBALHEADER) {
            actx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        }
        if (avcodec_open2(actx, acodec, nullptr) < 0) {
            avcodec_free_context(&actx);
            if (error_out) *error_out = "Failed to open pcm_s24le audio encoder";
            CloseSegment();
            return false;
        }
        avcodec_parameters_from_context(ast->codecpar, actx);
        ast->time_base = actx->time_base;
        audio_ctxs_.push_back(actx);
        audio_streams_.push_back(ast);
    }

    if (!(fmt_ctx_->oformat->flags & AVFMT_NOFILE)) {
        if (avio_open(&fmt_ctx_->pb, out_path.c_str(), AVIO_FLAG_WRITE) < 0) {
            if (error_out) *error_out = "Failed to open MXF output file: " + out_path;
            CloseSegment();
            return false;
        }
    }

    if (avformat_write_header(fmt_ctx_, nullptr) < 0) {
        if (error_out) *error_out = "avformat_write_header failed for MXF";
        CloseSegment();
        return false;
    }

    yuv_frame_ = av_frame_alloc();
    yuv_frame_->format = AV_PIX_FMT_YUV422P;
    yuv_frame_->width = cfg_.format.width;
    yuv_frame_->height = cfg_.format.height;
    yuv_frame_->color_primaries = AVCOL_PRI_BT709;
    yuv_frame_->color_trc = AVCOL_TRC_BT709;
    yuv_frame_->colorspace = AVCOL_SPC_BT709;
    yuv_frame_->color_range = AVCOL_RANGE_MPEG;
    av_frame_get_buffer(yuv_frame_, 32);

    audio_frame_ = av_frame_alloc();
    audio_frame_->format = AV_SAMPLE_FMT_S32;
    audio_frame_->sample_rate = cfg_.format.audio_sample_rate;
    av_channel_layout_default(&audio_frame_->ch_layout, 1);
    audio_frame_->nb_samples = cfg_.format.samples_per_frame;
    av_frame_get_buffer(audio_frame_, 0);

    packet_ = av_packet_alloc();

    sws_ctx_ = sws_getContext(
        cfg_.format.width, cfg_.format.height, AV_PIX_FMT_UYVY422,
        cfg_.format.width, cfg_.format.height, AV_PIX_FMT_YUV422P,
        SWS_POINT, nullptr, nullptr, nullptr);

    segment_video_pts_ = 0;
    segment_audio_pts_ = 0;

    {
        std::lock_guard<std::mutex> sl(status_mutex_);
        status_.current_file = out_path;
        if (segment_index_ == 1) {
            status_.start_tc = start_tc;
        }
    }
    BC_LOG_INFO("MxfWriter", "Opened MXF OP1a segment: " + out_path + " (TC=" + tc_str + ")");
    return true;
}

void MxfWriter::DrainEncoder(AVCodecContext* ctx, AVStream* stream) {
    if (!ctx || !stream || !fmt_ctx_) return;
    avcodec_send_frame(ctx, nullptr);
    while (avcodec_receive_packet(ctx, packet_) == 0) {
        av_packet_rescale_ts(packet_, ctx->time_base, stream->time_base);
        packet_->stream_index = stream->index;
        av_interleaved_write_frame(fmt_ctx_, packet_);
        av_packet_unref(packet_);
    }
}

void MxfWriter::CloseSegment() {
    if (fmt_ctx_) {
        if (video_ctx_ && video_stream_) {
            DrainEncoder(video_ctx_, video_stream_);
        }
        for (size_t i = 0; i < audio_ctxs_.size(); ++i) {
            DrainEncoder(audio_ctxs_[i], audio_streams_[i]);
        }
        if (fmt_ctx_->pb) {
            // Writes MXF Footer Partition & Random Index Pack (RIP) for clean NLE/Playout compatibility
            av_write_trailer(fmt_ctx_);
            avio_closep(&fmt_ctx_->pb);
        }
        avformat_free_context(fmt_ctx_);
        fmt_ctx_ = nullptr;
    }

    if (sws_ctx_) {
        sws_freeContext(sws_ctx_);
        sws_ctx_ = nullptr;
    }
    if (video_ctx_) avcodec_free_context(&video_ctx_);
    for (auto*& actx : audio_ctxs_) {
        if (actx) avcodec_free_context(&actx);
    }
    audio_ctxs_.clear();
    audio_streams_.clear();
    video_stream_ = nullptr;

    if (yuv_frame_) av_frame_free(&yuv_frame_);
    if (audio_frame_) av_frame_free(&audio_frame_);
    if (packet_) av_packet_free(&packet_);
}

void MxfWriter::EncodeFrame(const MediaFrame& frame) {
    if (!fmt_ctx_) {
        std::string err;
        if (!OpenSegment(frame.timecode, &err)) {
            BC_LOG_ERROR("MxfWriter", "OpenSegment failed: " + err);
            return;
        }
    }

    // 1. Convert UYVY -> YUV422P and encode video frame
    av_frame_make_writable(yuv_frame_);
    const uint8_t* src_planes[4] = { frame.video_data.data(), nullptr, nullptr, nullptr };
    int src_linesize[4] = { static_cast<int>(frame.format.video_line_stride()), 0, 0, 0 };
    sws_scale(sws_ctx_, src_planes, src_linesize, 0, cfg_.format.height, yuv_frame_->data, yuv_frame_->linesize);

    yuv_frame_->pts = segment_video_pts_++;
    if (cfg_.format.interlaced) {
        yuv_frame_->flags |= AV_FRAME_FLAG_INTERLACED;
        if (cfg_.format.top_field_first) {
            yuv_frame_->flags |= AV_FRAME_FLAG_TOP_FIELD_FIRST;
        }
    }

    if (avcodec_send_frame(video_ctx_, yuv_frame_) == 0) {
        while (avcodec_receive_packet(video_ctx_, packet_) == 0) {
            av_packet_rescale_ts(packet_, video_ctx_->time_base, video_stream_->time_base);
            packet_->stream_index = video_stream_->index;
            av_interleaved_write_frame(fmt_ctx_, packet_);
            av_packet_unref(packet_);
        }
    }

    // 2. De-interleave PCM channels into N x mono 24-bit PCM streams
    const int samples = frame.audio_samples;
    const int src_ch = frame.format.audio_channels;
    for (size_t ch = 0; ch < audio_ctxs_.size(); ++ch) {
        av_frame_make_writable(audio_frame_);
        audio_frame_->nb_samples = samples;
        audio_frame_->pts = segment_audio_pts_;
        int32_t* dst = reinterpret_cast<int32_t*>(audio_frame_->data[0]);

        if (static_cast<int>(ch) < src_ch && !frame.audio_data.empty()) {
            const int32_t* src = frame.audio_data.data();
            for (int s = 0; s < samples; ++s) {
                dst[s] = src[static_cast<size_t>(s) * static_cast<size_t>(src_ch) + ch];
            }
        } else {
            std::memset(dst, 0, static_cast<size_t>(samples) * sizeof(int32_t));
        }

        if (avcodec_send_frame(audio_ctxs_[ch], audio_frame_) == 0) {
            while (avcodec_receive_packet(audio_ctxs_[ch], packet_) == 0) {
                av_packet_rescale_ts(packet_, audio_ctxs_[ch]->time_base, audio_streams_[ch]->time_base);
                packet_->stream_index = audio_streams_[ch]->index;
                av_interleaved_write_frame(fmt_ctx_, packet_);
                av_packet_unref(packet_);
            }
        }
    }
    segment_audio_pts_ += samples;

    {
        std::lock_guard<std::mutex> sl(status_mutex_);
        status_.frames_written++;
        status_.last_tc = frame.timecode;
    }

    // 3. Automatic broadcast segment rotation
    if (frames_per_segment_ > 0 && segment_video_pts_ >= frames_per_segment_) {
        CloseSegment();
        segment_index_++;
        {
            std::lock_guard<std::mutex> sl(status_mutex_);
            status_.segments_completed++;
        }
    }
}

void MxfWriter::WorkerLoop() {
    while (true) {
        MediaFramePtr frame;
        {
            std::unique_lock<std::mutex> lock(queue_mutex_);
            queue_cv_.wait(lock, [this] {
                return !queue_.empty() || stop_requested_.load(std::memory_order_acquire);
            });
            if (queue_.empty() && stop_requested_.load(std::memory_order_acquire)) {
                break;
            }
            if (!queue_.empty()) {
                frame = std::move(queue_.front());
                queue_.pop_front();
                std::lock_guard<std::mutex> sl(status_mutex_);
                status_.queue_depth = queue_.size();
            }
        }
        if (frame) {
            EncodeFrame(*frame);
        }
    }

    CloseSegment();
}

} // namespace broadcast
