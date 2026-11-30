#include "broadcast/ipc/preview_shm.hpp"
#include "broadcast/core/logger.hpp"

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

extern "C" {
#include <libavcodec/avcodec.h>
#include <libswscale/swscale.h>
}

#include <cstring>

namespace broadcast {

namespace {

constexpr uint32_t kPreviewMagic = 0x42435056u; // 'BCPV'

std::string Base64Encode(const uint8_t* data, size_t len) {
    static const char kTbl[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    out.reserve(((len + 2) / 3) * 4);
    size_t i = 0;
    while (i + 2 < len) {
        uint32_t v = (static_cast<uint32_t>(data[i]) << 16) |
                     (static_cast<uint32_t>(data[i + 1]) << 8) |
                     static_cast<uint32_t>(data[i + 2]);
        out.push_back(kTbl[(v >> 18) & 0x3F]);
        out.push_back(kTbl[(v >> 12) & 0x3F]);
        out.push_back(kTbl[(v >> 6) & 0x3F]);
        out.push_back(kTbl[v & 0x3F]);
        i += 3;
    }
    if (i < len) {
        uint32_t v = static_cast<uint32_t>(data[i]) << 16;
        if (i + 1 < len) v |= static_cast<uint32_t>(data[i + 1]) << 8;
        out.push_back(kTbl[(v >> 18) & 0x3F]);
        out.push_back(kTbl[(v >> 12) & 0x3F]);
        out.push_back((i + 1 < len) ? kTbl[(v >> 6) & 0x3F] : '=');
        out.push_back('=');
    }
    return out;
}

} // namespace

PreviewShmPublisher::PreviewShmPublisher() = default;

PreviewShmPublisher::~PreviewShmPublisher() {
    Stop();
}

bool PreviewShmPublisher::Start(const std::string& shm_name, int src_width, int src_height, int preview_width, int preview_height) {
    Stop();
    shm_name_ = shm_name;
    src_w_ = src_width;
    src_h_ = src_height;
    dst_w_ = preview_width;
    dst_h_ = preview_height;

    slot_image_bytes_ = static_cast<size_t>(dst_w_) * static_cast<size_t>(dst_h_) * 4;
    total_shm_bytes_ = sizeof(PreviewShmHeader) + 2 * (2 * slot_image_bytes_);

#ifdef _WIN32
    int wlen = MultiByteToWideChar(CP_UTF8, 0, shm_name_.c_str(), -1, nullptr, 0);
    std::wstring wname(static_cast<size_t>(wlen), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, shm_name_.c_str(), -1, wname.data(), wlen);

    HANDLE h = CreateFileMappingW(
        INVALID_HANDLE_VALUE,
        nullptr,
        PAGE_READWRITE,
        static_cast<DWORD>((total_shm_bytes_ >> 32) & 0xFFFFFFFFULL),
        static_cast<DWORD>(total_shm_bytes_ & 0xFFFFFFFFULL),
        wname.c_str());
    if (h) {
        void* view = MapViewOfFile(h, FILE_MAP_ALL_ACCESS, 0, 0, total_shm_bytes_);
        if (view) {
            map_handle_ = h;
            map_view_ = static_cast<uint8_t*>(view);
            std::memset(map_view_, 0, sizeof(PreviewShmHeader));
            auto* hdr = reinterpret_cast<PreviewShmHeader*>(map_view_);
            hdr->magic = kPreviewMagic;
            hdr->version = 1;
            hdr->width = static_cast<uint32_t>(dst_w_);
            hdr->height = static_cast<uint32_t>(dst_h_);
            hdr->active_slot = 0;
            hdr->frame_seq = 0;
        } else {
            CloseHandle(h);
        }
    }
#endif

    sws_ctx_ = sws_getContext(
        src_w_, src_h_, AV_PIX_FMT_UYVY422,
        dst_w_, dst_h_, AV_PIX_FMT_BGRA,
        SWS_FAST_BILINEAR, nullptr, nullptr, nullptr);

    // Setup crisp HD MJPEG encoder for remote LAN MCR live preview (960x540, high quality)
    const AVCodec* mjpeg = avcodec_find_encoder(AV_CODEC_ID_MJPEG);
    if (mjpeg) {
        jpeg_ctx_ = avcodec_alloc_context3(mjpeg);
        jpeg_ctx_->width = net_w_;
        jpeg_ctx_->height = net_h_;
        jpeg_ctx_->pix_fmt = AV_PIX_FMT_YUVJ420P;
        jpeg_ctx_->time_base = AVRational{1, 25};
        jpeg_ctx_->flags |= AV_CODEC_FLAG_QSCALE;
        jpeg_ctx_->global_quality = FF_QP2LAMBDA * 2; // Sharp broadcast preview
        if (avcodec_open2(jpeg_ctx_, mjpeg, nullptr) == 0) {
            jpeg_frame_ = av_frame_alloc();
            jpeg_frame_->format = AV_PIX_FMT_YUVJ420P;
            jpeg_frame_->width = net_w_;
            jpeg_frame_->height = net_h_;
            av_frame_get_buffer(jpeg_frame_, 32);
            jpeg_pkt_ = av_packet_alloc();
            jpeg_sws_ctx_ = sws_getContext(
                src_w_, src_h_, AV_PIX_FMT_UYVY422,
                net_w_, net_h_, AV_PIX_FMT_YUVJ420P,
                SWS_BICUBIC | SWS_ACCURATE_RND, nullptr, nullptr, nullptr);
            if (jpeg_sws_ctx_) {
                const int* coeff = sws_getCoefficients(SWS_CS_ITU709);
                sws_setColorspaceDetails(jpeg_sws_ctx_, coeff, 0, coeff, 1, 0, 1 << 16, 1 << 16);
            }
        } else {
            avcodec_free_context(&jpeg_ctx_);
        }
    }

    running_.store(true, std::memory_order_release);
    worker_ = std::thread(&PreviewShmPublisher::WorkerLoop, this);
    BC_LOG_INFO("PreviewShm", "Preview active: SHM=" + shm_name_ + " (" +
                              std::to_string(dst_w_) + "x" + std::to_string(dst_h_) +
                              ") + LAN MJPEG (" + std::to_string(net_w_) + "x" + std::to_string(net_h_) + ")");
    return true;
}

void PreviewShmPublisher::Stop() {
    if (running_.exchange(false, std::memory_order_acq_rel)) {
        pending_cv_.notify_all();
        audio_cv_.notify_all();
        if (worker_.joinable()) worker_.join();
    }

    if (sws_ctx_) { sws_freeContext(sws_ctx_); sws_ctx_ = nullptr; }
    if (jpeg_sws_ctx_) { sws_freeContext(jpeg_sws_ctx_); jpeg_sws_ctx_ = nullptr; }
    if (jpeg_ctx_) avcodec_free_context(&jpeg_ctx_);
    if (jpeg_frame_) av_frame_free(&jpeg_frame_);
    if (jpeg_pkt_) av_packet_free(&jpeg_pkt_);

#ifdef _WIN32
    if (map_view_) {
        UnmapViewOfFile(map_view_);
        map_view_ = nullptr;
    }
    if (map_handle_) {
        CloseHandle(static_cast<HANDLE>(map_handle_));
        map_handle_ = nullptr;
    }
#endif
}

void PreviewShmPublisher::SubmitFrames(const MediaFramePtr& program, const MediaFramePtr& sdi_in) {
    if (!running_.load(std::memory_order_acquire)) return;

    // Push exact 48kHz 16-bit Stereo (Ch1/Ch2) PCM directly for gapless headphone monitoring (~5us)
    auto extract_stereo_s16 = [](const MediaFrame& f, std::vector<int16_t>& dst) {
        const int samples = f.audio_samples;
        const int ch = f.format.audio_channels;
        if (samples <= 0 || ch <= 0 || f.audio_data.empty()) return;
        dst.resize(static_cast<size_t>(samples) * 2);
        const int32_t* src = f.audio_data.data();
        for (int s = 0; s < samples; ++s) {
            const int32_t* row = src + static_cast<size_t>(s) * static_cast<size_t>(ch);
            dst[static_cast<size_t>(s) * 2 + 0] = static_cast<int16_t>(row[0] >> 16);
            dst[static_cast<size_t>(s) * 2 + 1] = static_cast<int16_t>((ch >= 2 ? row[1] : row[0]) >> 16);
        }
    };

    {
        std::lock_guard<std::mutex> al(audio_mutex_);
        if (program && program->audio_samples > 0) {
            AudioChunk c;
            c.seq = ++prog_audio_seq_;
            extract_stereo_s16(*program, c.pcm);
            prog_audio_ring_.push_back(std::move(c));
            if (prog_audio_ring_.size() > 16) prog_audio_ring_.pop_front();
        }
        if (sdi_in && sdi_in->audio_samples > 0) {
            AudioChunk c;
            c.seq = ++sdi_audio_seq_;
            extract_stereo_s16(*sdi_in, c.pcm);
            sdi_audio_ring_.push_back(std::move(c));
            if (sdi_audio_ring_.size() > 16) sdi_audio_ring_.pop_front();
        }
    }
    audio_cv_.notify_all();

    {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        pending_program_ = program;
        pending_sdi_in_ = sdi_in;
        has_pending_ = true;
    }
    pending_cv_.notify_one();
}

bool PreviewShmPublisher::WaitForNextAudioChunk(bool sdi_in_source, uint64_t& last_seq, std::vector<int16_t>& out_pcm, const std::atomic<bool>& keep_running) {
    std::unique_lock<std::mutex> lock(audio_mutex_);
    auto& ring = sdi_in_source ? sdi_audio_ring_ : prog_audio_ring_;
    auto& cur_seq = sdi_in_source ? sdi_audio_seq_ : prog_audio_seq_;

    bool ready = audio_cv_.wait_for(lock, std::chrono::milliseconds(250), [&] {
        return !running_.load(std::memory_order_acquire) ||
               !keep_running.load(std::memory_order_acquire) ||
               cur_seq > last_seq;
    });

    if (!running_.load(std::memory_order_acquire) || !keep_running.load(std::memory_order_acquire)) {
        return false;
    }
    if (!ready || ring.empty()) {
        out_pcm.clear();
        return true; // timeout heartbeat (no data yet)
    }

    // Find next sequential chunk (or jump to recent if subscriber lagged)
    const AudioChunk* chosen = nullptr;
    for (const auto& c : ring) {
        if (c.seq > last_seq) {
            chosen = &c;
            break;
        }
    }
    if (!chosen) chosen = &ring.back();
    last_seq = chosen->seq;
    out_pcm = chosen->pcm;
    return true;
}

void PreviewShmPublisher::GetLatestJpegsBase64(std::string& program_b64, std::string& sdi_in_b64, uint64_t& seq) const {
    std::lock_guard<std::mutex> lock(jpeg_mutex_);
    program_b64 = latest_prog_jpeg_b64_;
    sdi_in_b64 = latest_sdi_jpeg_b64_;
    seq = latest_jpeg_seq_;
}

void PreviewShmPublisher::ScaleUyvyToBgra(const MediaFrame& src, uint8_t* dst_bgra) {
    if (!sws_ctx_ || !dst_bgra || src.video_data.empty()) return;
    const uint8_t* src_planes[4] = { src.video_data.data(), nullptr, nullptr, nullptr };
    int src_linesize[4] = { static_cast<int>(src.format.video_line_stride()), 0, 0, 0 };
    uint8_t* dst_planes[4] = { dst_bgra, nullptr, nullptr, nullptr };
    int dst_linesize[4] = { dst_w_ * 4, 0, 0, 0 };
    sws_scale(sws_ctx_, src_planes, src_linesize, 0, src.format.height, dst_planes, dst_linesize);
}

std::string PreviewShmPublisher::EncodeUyvyToJpegBase64(const MediaFrame& src) {
    if (!jpeg_ctx_ || !jpeg_sws_ctx_ || !jpeg_frame_ || !jpeg_pkt_ || src.video_data.empty()) {
        return "";
    }
    av_frame_make_writable(jpeg_frame_);
    const uint8_t* src_planes[4] = { src.video_data.data(), nullptr, nullptr, nullptr };
    int src_linesize[4] = { static_cast<int>(src.format.video_line_stride()), 0, 0, 0 };
    sws_scale(jpeg_sws_ctx_, src_planes, src_linesize, 0, src.format.height, jpeg_frame_->data, jpeg_frame_->linesize);
    jpeg_frame_->pts++;
    jpeg_frame_->quality = jpeg_ctx_->global_quality;

    if (avcodec_send_frame(jpeg_ctx_, jpeg_frame_) != 0) return "";
    if (avcodec_receive_packet(jpeg_ctx_, jpeg_pkt_) != 0) return "";
    std::string b64 = Base64Encode(jpeg_pkt_->data, static_cast<size_t>(jpeg_pkt_->size));
    av_packet_unref(jpeg_pkt_);
    return b64;
}

void PreviewShmPublisher::WorkerLoop() {
    uint64_t seq = 0;
    while (running_.load(std::memory_order_acquire)) {
        MediaFramePtr prog;
        MediaFramePtr sdi;
        {
            std::unique_lock<std::mutex> lock(pending_mutex_);
            pending_cv_.wait(lock, [this] {
                return has_pending_ || !running_.load(std::memory_order_acquire);
            });
            if (!running_.load(std::memory_order_acquire)) break;
            prog = std::move(pending_program_);
            sdi = std::move(pending_sdi_in_);
            has_pending_ = false;
        }

        ++seq;

        // 1. Local zero-copy Shared Memory update (25 fps)
        if (map_view_) {
            auto* hdr = reinterpret_cast<PreviewShmHeader*>(map_view_);
            uint32_t write_slot = (hdr->active_slot == 0) ? 1u : 0u;
            uint8_t* slot_base = map_view_ + sizeof(PreviewShmHeader) + static_cast<size_t>(write_slot) * (2 * slot_image_bytes_);
            uint8_t* prog_dst = slot_base;
            uint8_t* sdi_dst = slot_base + slot_image_bytes_;

            uint32_t flags = 0;
            if (prog) {
                ScaleUyvyToBgra(*prog, prog_dst);
                std::string tc = prog->timecode.ToString();
                std::strncpy(hdr->program_tc, tc.c_str(), sizeof(hdr->program_tc) - 1);
                std::memcpy(hdr->program_vu, prog->audio_peak_dbfs.data(), sizeof(hdr->program_vu));
                flags |= 1u;
            }
            if (sdi) {
                ScaleUyvyToBgra(*sdi, sdi_dst);
                std::string tc = sdi->timecode.ToString();
                std::strncpy(hdr->sdi_in_tc, tc.c_str(), sizeof(hdr->sdi_in_tc) - 1);
                std::memcpy(hdr->sdi_in_vu, sdi->audio_peak_dbfs.data(), sizeof(hdr->sdi_in_vu));
                flags |= 2u;
            }

            hdr->flags = flags;
            std::atomic_thread_fence(std::memory_order_release);
            hdr->active_slot = write_slot;
            hdr->frame_seq = seq;
        }

        // 2. Remote LAN MJPEG preview snapshot (~12.5 fps -> every 2nd frame)
        if ((seq & 1) == 0) {
            std::string p_b64 = prog ? EncodeUyvyToJpegBase64(*prog) : "";
            std::string s_b64 = sdi ? EncodeUyvyToJpegBase64(*sdi) : "";
            std::lock_guard<std::mutex> jl(jpeg_mutex_);
            if (!p_b64.empty()) latest_prog_jpeg_b64_ = std::move(p_b64);
            if (!s_b64.empty()) latest_sdi_jpeg_b64_ = std::move(s_b64);
            latest_jpeg_seq_ = seq;
        }
    }
}

} // namespace broadcast
