#pragma once

#include "broadcast/core/config.hpp"
#include "broadcast/core/frame_pool.hpp"
#include "broadcast/core/spsc_ring_buffer.hpp"
#include "broadcast/core/types.hpp"
#include "broadcast/media/mxf_probe.hpp"
#include "broadcast/media/mxf_reader.hpp"
#include "broadcast/media/mxf_writer.hpp"

#include <atomic>
#include <condition_variable>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace broadcast {

enum class PlaylistItemType {
    Clip = 0,
    LiveSdi = 1
};

enum class PlaylistItemState {
    Ready = 0,
    Cued = 1,
    OnAir = 2,
    Done = 3,
    Error = 4
};

struct PlaylistItem {
    std::string id;
    PlaylistItemType type = PlaylistItemType::Clip;
    std::string title;
    std::string file_path;
    int64_t in_frame = 0;
    int64_t out_frame = -1;       // -1 = full clip duration
    int64_t duration_frames = 0;
    bool loop = false;
    PlaylistItemState state = PlaylistItemState::Ready;
    std::string error_message;
    std::string logo_file;        // Optional per-item auto logo (e.g. Semerkand_Tv_Logo_Corner_HD_Reklam.png or "OFF")
    std::string category;         // MAM category (e.g. Reklam, Dini, Haber, Tanıtım)
    bool file_missing = false;    // True if physical file does not exist on playout disk
    std::string warning_text;     // Non-fatal broadcast compliance/audio/duration warning
    std::string start_mode = "auto"; // "auto" | "hold_first" (Reji: ilk karede dur)
    std::string end_mode = "next";   // "next" | "hold_last" (son karede dur) | "loop" | "stop"
};

enum class TransportState {
    Stopped = 0,
    Cued = 1,
    Playing = 2,
    Paused = 3
};

struct EngineTelemetry {
    std::string node_id;
    std::string role;
    std::string video_standard;
    TransportState transport_state = TransportState::Stopped;
    std::string hold_state; // "" | "HOLD_FIRST" | "HOLD_LAST"
    bool live_override = false;
    bool emergency_slate = false;
    FrameSource active_source = FrameSource::Black;

    std::string active_item_id;
    std::string active_item_title;
    std::string cued_item_id;
    std::string cued_item_title;

    int64_t clip_current_frame = 0;
    int64_t clip_total_frames = 0;
    int64_t clip_remaining_frames = 0;

    Timecode program_tc;
    Timecode sdi_in_tc;
    uint64_t total_program_frames = 0;
    uint64_t total_capture_frames = 0;
    uint64_t underrun_frames = 0;
    uint64_t gapless_switches = 0;
    uint64_t audio_shortfall_frames = 0;
    uint64_t audio_silence_frames = 0;
    uint64_t audio_clip_frames = 0;
    uint64_t frame_pool_overflows = 0;
    double avg_decode_ms = 0.0;
    double max_decode_ms = 0.0;

    size_t playout_buffer_depth = 0;
    size_t playout_buffer_capacity = 0;
    size_t capture_buffer_depth = 0;
    size_t frame_pool_in_use = 0;
    size_t frame_pool_capacity = 0;

    std::array<float, kMaxAudioChannels> program_vu_dbfs{};
    std::array<float, kMaxAudioChannels> sdi_in_vu_dbfs{};
    IngestStatus ingest;

    // Self-Healing Broadcast Watchdog & Failsafe Loop Telemetry
    bool black_alarm_active = false;
    double black_screen_sec = 0.0;
    bool freeze_alarm_active = false;
    double freeze_frame_sec = 0.0;
    bool decode_stall_alarm_active = false;
    double decode_stall_sec = 0.0;
    bool silence_alarm_active = false;
    double audio_silence_sec = 0.0;
    bool failsafe_loop_active = false;
    std::string failsafe_clip_path;
    uint64_t auto_skip_count = 0;
    std::string active_alarm_code;
    std::string active_alarm_message;
};

// Dedicated background decoder slot feeding a wait-free SPSC ring buffer.
class DecoderSlot {
public:
    DecoderSlot(std::shared_ptr<FramePool> pool, const VideoFormatSpec& format, size_t ring_capacity);
    ~DecoderSlot();

    bool Load(const PlaylistItem& item, std::string* error_out = nullptr);
    void Unload();

    bool TryPopFrame(MediaFramePtr& out);
    void SetLoop(bool enabled) { loop_flag_.store(enabled, std::memory_order_release); }
    bool IsLoaded() const { return loaded_.load(std::memory_order_acquire); }
    bool IsEof() const { return eof_.load(std::memory_order_acquire) && ring_.Empty(); }
    bool HasError() const { return has_error_.load(std::memory_order_acquire); }
    size_t BufferDepth() const { return ring_.Size(); }
    size_t BufferCapacity() const { return ring_.Capacity(); }

    std::string ItemId() const;
    int64_t TotalFrames() const { return total_frames_.load(std::memory_order_acquire); }
    int64_t DecodedFrame() const { return decoded_frame_.load(std::memory_order_acquire); }
    int64_t RemainingFrames(int64_t played_frame) const;

private:
    void DecodeLoop(std::unique_ptr<MxfReader> reader);

    std::shared_ptr<FramePool> pool_;
    VideoFormatSpec format_;
    SpscRingBuffer<MediaFramePtr> ring_;

    mutable std::mutex meta_mutex_;
    PlaylistItem item_;
    std::string last_error_;

    std::atomic<bool> stop_flag_{false};
    std::atomic<bool> loop_flag_{false};
    std::atomic<bool> loaded_{false};
    std::atomic<bool> eof_{false};
    std::atomic<bool> has_error_{false};
    std::atomic<int64_t> total_frames_{0};
    std::atomic<int64_t> decoded_frame_{0};

    std::thread worker_;
};

// Master Playout + Live Switcher + Ingest Engine.
class PlaylistEngine {
public:
    using PreviewCallback = std::function<void(const MediaFramePtr& program, const MediaFramePtr& sdi_in)>;

    explicit PlaylistEngine(const EngineConfig& config);
    ~PlaylistEngine();

    bool Initialize();
    void Shutdown();

    void SetPreviewCallback(PreviewCallback cb);
    void SetOverlayCompositor(OverlayCompositor* compositor);

    // Real-time callbacks invoked by IVideoIOBackend (AJA / DeckLink / Virtual)
    MediaFramePtr PullProgramFrame(int64_t output_seq);
    void PushCapturedFrame(MediaFramePtr frame);

    // Playlist Management
    struct BatchItemSpec {
        bool is_live = false;
        std::string file_path;
        std::string title;
        int64_t in_frame = 0;
        int64_t out_frame = -1;
        bool loop = false;
        std::string logo_file;
        std::string category;
        bool allow_missing = true;
        int64_t expected_duration_frames = 0;
        std::string start_mode = "auto";
        std::string end_mode = "next";
    };

    std::vector<PlaylistItem> GetPlaylist() const;
    std::string AddClip(const std::string& file_path, int64_t in_frame = 0, int64_t out_frame = -1, bool loop = false, std::string* error_out = nullptr);
    std::string AddClipEx(const std::string& file_path, const std::string& title_override,
                          int64_t in_frame, int64_t out_frame, bool loop,
                          const std::string& logo_file, const std::string& category,
                          bool allow_missing, int64_t expected_duration_frames,
                          int insert_index, std::string* error_out = nullptr);
    std::vector<std::string> AddItemsBatch(const std::vector<BatchItemSpec>& specs);
    std::string AddLiveItem(const std::string& title, int64_t duration_frames = 0, int insert_index = -1, const std::string& logo_file = "");
    bool RemoveItem(const std::string& item_id);
    bool MoveItem(const std::string& item_id, size_t to_index);
    bool UpdateItem(const std::string& item_id, const std::string* title,
                    const std::string* logo_file, const std::string* category,
                    const int64_t* in_frame, const int64_t* out_frame,
                    const bool* loop, std::string* error_out = nullptr,
                    const std::string* start_mode = nullptr,
                    const std::string* end_mode = nullptr);
    struct ClipsCleanupReport {
        bool dry_run = true;
        int total_scanned = 0;
        int protected_count = 0;
        int skipped_recent_count = 0;
        int candidate_count = 0;
        int deleted_count = 0;
        int failed_count = 0;
        uint64_t candidate_bytes = 0;
        uint64_t freed_bytes = 0;
        std::vector<std::string> sample_files;
    };

    int VerifyPlaylistFiles();
    ClipsCleanupReport CleanupUnusedClips(const std::vector<std::string>& extra_protected_filenames,
                                          int min_age_hours,
                                          bool dry_run);
    void ClearPlaylist();

    // Transport Controls
    bool CueItem(const std::string& item_id, std::string* error_out = nullptr);
    bool CueHoldFirst(const std::string& item_id, std::string* error_out = nullptr);
    bool Play(std::string* error_out = nullptr);
    void Pause();
    void Stop();
    bool TakeNext(std::string* error_out = nullptr);
    bool JumpToItem(const std::string& item_id, std::string* error_out = nullptr);
    void SetLiveOverride(bool enabled);
    void SetEmergencySlate(bool enabled);

    // Ingest Controls (MXF OP1a XDCAM HD422 50Mbps)
    bool StartIngest(const std::string& source, const std::string& prefix, int segment_minutes, std::string* error_out = nullptr);
    void StopIngest();

    // Telemetry & Persistence
    EngineTelemetry GetTelemetry() const;
    void ResetHealthCounters();
    bool SaveState() const;
    bool LoadState();

    const EngineConfig& Config() const { return config_; }
    void UpdateRuntimeConfig(const EngineConfig& cfg);
    std::shared_ptr<FramePool> Pool() const { return pool_; }

private:
    int FindItemIndexLocked(const std::string& item_id) const;
    int FindNextRunnableIndexLocked(int after_index) const;
    void TriggerPrerollNextLocked();
    void RequestFailsafeSlotLoad();
    void RequestFailsafeSlotUnload();
    void PrerollWorkerLoop();
    void AdvanceToNextOnAir(bool from_fault = false, const std::string& fault_reason = "");
    void ResetWatchdogCounters();
    void AnalyzeVideoWatchdog(const MediaFramePtr& frame, bool is_playing_clip, bool is_playing_live, bool is_underrun_hold,
                              bool audio_is_dead, bool& trigger_autoskip_out, std::string& skip_reason_out);
    void ApplyItemLogoIfConfigured(const PlaylistItem& item);
    MediaFramePtr MakeFailsafeFrame(int64_t output_seq, const std::string& reason, bool allow_failsafe_clip = false);
    MediaFramePtr MakeHoldOrBlackFrame(int64_t output_seq, const MediaFramePtr& hold_src, const std::string& reason);
    std::string GenerateItemId();

    EngineConfig config_;
    std::shared_ptr<FramePool> pool_;

    std::unique_ptr<DecoderSlot> slots_[2];
    std::unique_ptr<DecoderSlot> failsafe_slot_;
    int active_slot_idx_ = 0;
    int standby_slot_idx_ = 1;

    SpscRingBuffer<MediaFramePtr> capture_ring_;
    mutable std::mutex latest_capture_mutex_;
    MediaFramePtr latest_capture_frame_;
    Timecode latest_sdi_in_tc_;
    std::array<float, kMaxAudioChannels> latest_sdi_in_vu_{};

    MxfWriter mxf_writer_;
    std::string ingest_source_ = "sdi_in";

    mutable std::mutex state_mutex_;
    std::vector<PlaylistItem> playlist_;
    int active_index_ = -1;
    int cued_index_ = -1;
    TransportState transport_state_ = TransportState::Stopped;
    std::string hold_state_;
    bool live_override_ = false;
    bool emergency_slate_ = false;
    bool rundown_exhausted_failsafe_ = false;
    int64_t active_live_elapsed_frames_ = 0;
    int64_t active_clip_played_frames_ = 0;
    MediaFramePtr paused_hold_frame_;

    // Background preroll & failsafe-loader thread (real-time SDI thread NEVER touches disk!)
    std::mutex preroll_mutex_;
    std::condition_variable preroll_cv_;
    bool preroll_stop_ = false;
    bool preroll_pending_ = false;
    PlaylistItem preroll_target_item_;
    int preroll_target_slot_ = 1;
    bool failsafe_load_pending_ = false;
    bool failsafe_unload_pending_ = false;
    std::atomic<bool> failsafe_loop_active_{false};
    int64_t last_failsafe_retry_ms_ = 0;
    std::thread preroll_thread_;

    // Telemetry & Watchdog counters
    std::atomic<uint64_t> total_program_frames_{0};
    std::atomic<uint64_t> total_capture_frames_{0};
    std::atomic<uint64_t> underrun_frames_{0};
    std::atomic<uint64_t> gapless_switches_{0};
    std::atomic<uint64_t> audio_shortfall_frames_{0};
    std::atomic<uint64_t> audio_silence_frames_{0};
    std::atomic<uint64_t> audio_clip_frames_{0};
    std::atomic<uint64_t> auto_skip_count_{0};
    std::atomic<uint64_t> consecutive_silent_frames_{0};
    std::atomic<uint64_t> consecutive_low_audio_frames_{0};
    std::atomic<bool> silence_alarm_active_{false};
    std::atomic<uint64_t> consecutive_black_frames_{0};
    std::atomic<bool> black_alarm_active_{false};
    std::atomic<uint64_t> consecutive_frozen_frames_{0};
    std::atomic<bool> freeze_alarm_active_{false};
    std::atomic<uint64_t> consecutive_underrun_frames_{0};
    std::atomic<bool> decode_stall_alarm_active_{false};
    std::array<uint8_t, 144> prev_luma_samples_{};
    bool has_prev_luma_samples_ = false;
    double decode_ms_sum_ = 0.0;
    uint64_t decode_ms_count_ = 0;
    double max_decode_ms_ = 0.0;
    std::atomic<uint64_t> id_counter_{1};

    mutable std::mutex telemetry_mutex_;
    Timecode last_program_tc_;
    FrameSource last_active_source_ = FrameSource::Black;
    std::array<float, kMaxAudioChannels> last_program_vu_{};

    std::mutex preview_cb_mutex_;
    PreviewCallback preview_cb_;
    std::atomic<OverlayCompositor*> compositor_{nullptr};
};

} // namespace broadcast
