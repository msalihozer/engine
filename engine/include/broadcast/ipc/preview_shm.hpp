#pragma once

#include "broadcast/core/types.hpp"

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

struct SwsContext;
struct AVCodecContext;
struct AVFrame;
struct AVPacket;

namespace broadcast {

#pragma pack(push, 1)
struct PreviewShmHeader {
    uint32_t magic;            // 0x42435056 ('BCPV')
    uint32_t version;          // 1
    uint32_t width;            // 640
    uint32_t height;           // 360
    uint32_t active_slot;      // 0 or 1 (double buffered)
    uint32_t flags;            // bit0=has_program, bit1=has_sdi_in
    uint64_t frame_seq;        // monotonic published frame counter
    char program_tc[16];       // "HH:MM:SS:FF\0"
    char sdi_in_tc[16];        // "HH:MM:SS:FF\0"
    float program_vu[16];      // dBFS per channel
    float sdi_in_vu[16];       // dBFS per channel
    uint8_t reserved[64];
};
#pragma pack(pop)

// Publishes low-latency BGRA proxy video (Program + SDI In) to Windows Shared Memory (local UI)
// AND keeps latest MJPEG snapshots in memory for remote LAN MCR preview (BroadcastControlUI).
class PreviewShmPublisher {
public:
    PreviewShmPublisher();
    ~PreviewShmPublisher();

    bool Start(const std::string& shm_name, int src_width, int src_height, int preview_width, int preview_height);
    void Stop();

    // Non-blocking submit from real-time playout thread
    void SubmitFrames(const MediaFramePtr& program, const MediaFramePtr& sdi_in);

    // Thread-safe getter for remote LAN preview over ControlServer RPC
    void GetLatestJpegsBase64(std::string& program_b64, std::string& sdi_in_b64, uint64_t& seq) const;

    // Blocks until next 48kHz 16-bit Stereo PCM chunk is available for LAN headphone monitoring.
    bool WaitForNextAudioChunk(bool sdi_in_source, uint64_t& last_seq, std::vector<int16_t>& out_pcm, const std::atomic<bool>& keep_running);

private:
    void WorkerLoop();
    void ScaleUyvyToBgra(const MediaFrame& src, uint8_t* dst_bgra);
    std::string EncodeUyvyToJpegBase64(const MediaFrame& src);

    std::string shm_name_;
    int src_w_ = 1920;
    int src_h_ = 1080;
    int dst_w_ = 640;
    int dst_h_ = 360;
    int net_w_ = 960;
    int net_h_ = 540;

    void* map_handle_ = nullptr;
    uint8_t* map_view_ = nullptr;
    size_t total_shm_bytes_ = 0;
    size_t slot_image_bytes_ = 0;

    SwsContext* sws_ctx_ = nullptr;
    SwsContext* jpeg_sws_ctx_ = nullptr;
    AVCodecContext* jpeg_ctx_ = nullptr;
    AVFrame* jpeg_frame_ = nullptr;
    AVPacket* jpeg_pkt_ = nullptr;

    mutable std::mutex jpeg_mutex_;
    std::string latest_prog_jpeg_b64_;
    std::string latest_sdi_jpeg_b64_;
    uint64_t latest_jpeg_seq_ = 0;

    struct AudioChunk {
        uint64_t seq = 0;
        std::vector<int16_t> pcm; // interleaved 48kHz stereo s16le (Ch1/Ch2)
    };
    mutable std::mutex audio_mutex_;
    std::condition_variable audio_cv_;
    std::deque<AudioChunk> prog_audio_ring_;
    std::deque<AudioChunk> sdi_audio_ring_;
    uint64_t prog_audio_seq_ = 0;
    uint64_t sdi_audio_seq_ = 0;

    std::atomic<bool> running_{false};
    std::mutex pending_mutex_;
    std::condition_variable pending_cv_;
    MediaFramePtr pending_program_;
    MediaFramePtr pending_sdi_in_;
    bool has_pending_ = false;
    std::thread worker_;
};

} // namespace broadcast
