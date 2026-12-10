#pragma once

#include "broadcast/core/types.hpp"

#include <cstdint>
#include <deque>
#include <memory>
#include <string>
#include <vector>

struct AVFormatContext;
struct AVCodecContext;
struct AVFrame;
struct AVPacket;
struct SwsContext;
struct SwrContext;

namespace broadcast {

// Frame-accurate broadcast MXF OP1a reader.
// Supports both single multi-channel audio stream and multiple mono PCM streams (XDCAM HD422 standard).
// Always outputs canonical target VideoFormatSpec (1080i50 UYVY 4:2:2 + exact 1920 samples/frame s32 PCM).
class MxfReader {
public:
    MxfReader();
    ~MxfReader();

    MxfReader(const MxfReader&) = delete;
    MxfReader& operator=(const MxfReader&) = delete;

    bool Open(const std::string& path, const VideoFormatSpec& target_format, std::string* error_out = nullptr);
    void Close();

    bool SeekToFrame(int64_t frame_index);
    // Reads next frame into pre-allocated MediaFrame. Returns false on EOF or error.
    bool ReadNextFrame(MediaFrame& out_frame, bool* eof_out = nullptr);

    bool IsOpen() const { return fmt_ctx_ != nullptr; }
    int64_t TotalFrames() const { return total_frames_; }
    int64_t CurrentFrame() const { return current_frame_; }
    Timecode StartTimecode() const { return start_tc_; }
    const std::string& FilePath() const { return file_path_; }

private:
    struct AudioTrack {
        int stream_index = -1;
        AVCodecContext* codec_ctx = nullptr;
        SwrContext* swr_ctx = nullptr;
        int out_channels = 0;
        std::deque<int32_t> fifo; // interleaved samples for this track (at target sample rate)
    };

    bool DecodeUntilOneVideoFrame(bool* eof_out);
    void ProcessAudioPacket(AudioTrack& track, AVPacket* pkt);
    void FillFrameAudio(MediaFrame& out_frame);
    void ConvertVideoToTarget(AVFrame* src_frame, MediaFrame& out_frame);

    std::string file_path_;
    VideoFormatSpec target_format_;
    AVFormatContext* fmt_ctx_ = nullptr;
    AVCodecContext* video_ctx_ = nullptr;
    SwsContext* sws_ctx_ = nullptr;
    AVFrame* video_frame_ = nullptr;
    AVFrame* audio_frame_ = nullptr;
    AVPacket* packet_ = nullptr;

    int video_stream_idx_ = -1;
    std::vector<AudioTrack> audio_tracks_;
    std::deque<AVPacket*> pending_video_packets_;
    int64_t total_frames_ = 0;
    int64_t current_frame_ = 0;
    Timecode start_tc_;
    bool flushing_ = false;
    bool eof_reached_ = false;
    bool has_prefetched_video_frame_ = false;
};

} // namespace broadcast
