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

struct AVFormatContext;
struct AVCodecContext;
struct AVStream;
struct AVFrame;
struct AVPacket;
struct SwsContext;

namespace broadcast {

struct MxfWriterConfig {
    VideoFormatSpec format = VideoFormatSpec::FromString("1080i50", 8);
    int64_t video_bitrate_bps = 50000000; // 50 Mbps XDCAM HD422
    int gop_size = 12;
    int b_frames = 2;
    int audio_channels = 8;               // Written as 8x mono 24-bit 48kHz PCM (SMPTE RDD 9 OP1a)
    int segment_minutes = 60;             // 0 = single file without rotation
    std::string output_directory;
    std::string file_prefix = "INGEST";
    std::string source_name = "sdi_in";   // "sdi_in" | "program"
};

struct IngestStatus {
    bool active = false;
    std::string source_name;
    std::string current_file;
    uint64_t frames_written = 0;
    uint64_t frames_dropped = 0;
    uint32_t segments_completed = 0;
    size_t queue_depth = 0;
    Timecode start_tc;
    Timecode last_tc;
};

// Broadcast-compliant 1080i50 MXF OP1a XDCAM HD422 50Mbps recorder.
// Runs encoding/muxing on a dedicated worker thread so it never stalls real-time SDI I/O.
class MxfWriter {
public:
    MxfWriter();
    ~MxfWriter();

    MxfWriter(const MxfWriter&) = delete;
    MxfWriter& operator=(const MxfWriter&) = delete;

    bool Start(const MxfWriterConfig& cfg, std::string* error_out = nullptr);
    void Stop();

    // Non-blocking frame enqueue from real-time Playout or Capture thread
    bool PushFrame(const MediaFramePtr& frame);

    bool IsActive() const { return active_.load(std::memory_order_acquire); }
    IngestStatus GetStatus() const;

private:
    bool OpenSegment(const Timecode& start_tc, std::string* error_out);
    void CloseSegment();
    void EncodeFrame(const MediaFrame& frame);
    void DrainEncoder(AVCodecContext* ctx, AVStream* stream);
    void WorkerLoop();
    std::string BuildSegmentFilename(int segment_index) const;

    MxfWriterConfig cfg_;
    std::atomic<bool> active_{false};
    std::atomic<bool> stop_requested_{false};

    mutable std::mutex queue_mutex_;
    std::condition_variable queue_cv_;
    std::deque<MediaFramePtr> queue_;
    static constexpr size_t kMaxQueueFrames = 100; // 4 seconds buffer

    std::thread worker_;

    // FFmpeg muxer/encoder state (owned solely by worker thread)
    AVFormatContext* fmt_ctx_ = nullptr;
    AVCodecContext* video_ctx_ = nullptr;
    AVStream* video_stream_ = nullptr;
    std::vector<AVCodecContext*> audio_ctxs_;
    std::vector<AVStream*> audio_streams_;
    SwsContext* sws_ctx_ = nullptr;
    AVFrame* yuv_frame_ = nullptr;
    AVFrame* audio_frame_ = nullptr;
    AVPacket* packet_ = nullptr;

    int64_t segment_video_pts_ = 0;
    int64_t segment_audio_pts_ = 0;
    int segment_index_ = 0;
    int64_t frames_per_segment_ = 0;

    mutable std::mutex status_mutex_;
    IngestStatus status_;
};

} // namespace broadcast
