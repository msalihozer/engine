#include "broadcast/scheduler/playlist_engine.hpp"
#include "broadcast/core/json.hpp"
#include "broadcast/core/logger.hpp"
#include "broadcast/scheduler/failsafe_generator.hpp"

#include <algorithm>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <unordered_map>
#include <unordered_set>

namespace broadcast {

namespace {
std::filesystem::path Utf8ToPath(const std::string& utf8) {
    return std::filesystem::u8path(utf8);
}

std::string PathToUtf8(const std::filesystem::path& p) {
    auto u8 = p.u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}
} // namespace

// ============================================================================
// DecoderSlot
// ============================================================================

DecoderSlot::DecoderSlot(std::shared_ptr<FramePool> pool, const VideoFormatSpec& format, size_t ring_capacity)
    : pool_(std::move(pool)), format_(format), ring_(ring_capacity) {}

DecoderSlot::~DecoderSlot() {
    Unload();
}

bool DecoderSlot::Load(const PlaylistItem& item, std::string* error_out) {
    Unload();

    // Open MXF once and hand ownership directly to DecodeLoop (avoids slow double-open)
    auto reader = std::make_unique<MxfReader>();
    std::string err;
    if (!reader->Open(item.file_path, format_, &err)) {
        if (error_out) *error_out = err;
        has_error_.store(true, std::memory_order_release);
        return false;
    }
    int64_t file_frames = reader->TotalFrames();

    {
        std::lock_guard<std::mutex> lock(meta_mutex_);
        item_ = item;
        if (item_.out_frame <= 0 || (file_frames > 0 && item_.out_frame > file_frames)) {
            item_.out_frame = file_frames;
        }
        int64_t eff_total = (item_.out_frame > item_.in_frame) ? (item_.out_frame - item_.in_frame) : file_frames;
        total_frames_.store(eff_total, std::memory_order_release);
    }

    stop_flag_.store(false, std::memory_order_release);
    loop_flag_.store(item.loop || item.end_mode == "loop", std::memory_order_release);
    eof_.store(false, std::memory_order_release);
    has_error_.store(false, std::memory_order_release);
    decoded_frame_.store(0, std::memory_order_release);
    loaded_.store(true, std::memory_order_release);

    worker_ = std::thread(&DecoderSlot::DecodeLoop, this, std::move(reader));
    return true;
}

void DecoderSlot::Unload() {
    stop_flag_.store(true, std::memory_order_release);
    if (worker_.joinable()) {
        worker_.join();
    }
    ring_.Clear();
    loaded_.store(false, std::memory_order_release);
    eof_.store(false, std::memory_order_release);
    has_error_.store(false, std::memory_order_release);
    total_frames_.store(0, std::memory_order_release);
    decoded_frame_.store(0, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(meta_mutex_);
        item_ = PlaylistItem{};
    }
}

bool DecoderSlot::TryPopFrame(MediaFramePtr& out) {
    return ring_.TryPop(out);
}

std::string DecoderSlot::ItemId() const {
    std::lock_guard<std::mutex> lock(meta_mutex_);
    return item_.id;
}

int64_t DecoderSlot::RemainingFrames(int64_t played_frame) const {
    int64_t total = total_frames_.load(std::memory_order_acquire);
    if (total <= 0) return -1;
    return std::max<int64_t>(0, total - played_frame);
}

void DecoderSlot::DecodeLoop(std::unique_ptr<MxfReader> reader_ptr) {
    PlaylistItem local_item;
    {
        std::lock_guard<std::mutex> lock(meta_mutex_);
        local_item = item_;
    }

    if (!reader_ptr || !reader_ptr->IsOpen()) {
        reader_ptr = std::make_unique<MxfReader>();
        std::string err;
        if (!reader_ptr->Open(local_item.file_path, format_, &err)) {
            BC_LOG_ERROR("DecoderSlot", "Open failed: " + err);
            has_error_.store(true, std::memory_order_release);
            eof_.store(true, std::memory_order_release);
            return;
        }
    }
    MxfReader& reader = *reader_ptr;

    if (local_item.in_frame > 0) {
        reader.SeekToFrame(local_item.in_frame);
    }

    int64_t local_decoded = 0;
    const int64_t max_frames = (local_item.out_frame > local_item.in_frame)
                                   ? (local_item.out_frame - local_item.in_frame)
                                   : -1;

    while (!stop_flag_.load(std::memory_order_acquire)) {
        if (ring_.Size() >= ring_.Capacity() - 1) {
            std::this_thread::sleep_for(std::chrono::milliseconds(4));
            continue;
        }

        auto frame = pool_->Acquire();
        bool reached_eof = false;
        bool ok = reader.ReadNextFrame(*frame, &reached_eof);

        if (!ok || (max_frames > 0 && local_decoded >= max_frames)) {
            if (loop_flag_.load(std::memory_order_acquire) && !stop_flag_.load(std::memory_order_acquire)) {
                reader.SeekToFrame(local_item.in_frame);
                local_decoded = 0;
                decoded_frame_.store(0, std::memory_order_release);
                continue;
            }
            eof_.store(true, std::memory_order_release);
            break;
        }

        frame->source_label = local_item.title;
        frame->frame_index = local_decoded;

        while (!stop_flag_.load(std::memory_order_acquire) && !ring_.TryPush(frame)) {
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        }

        local_decoded++;
        decoded_frame_.store(local_decoded, std::memory_order_release);
    }

    reader.Close();
}

// ============================================================================
// PlaylistEngine
// ============================================================================

PlaylistEngine::PlaylistEngine(const EngineConfig& config)
    : config_(config),
      capture_ring_(static_cast<size_t>(std::max(8, config.capture_ring_frames))) {
    last_program_vu_.fill(-96.0f);
    latest_sdi_in_vu_.fill(-96.0f);
}

PlaylistEngine::~PlaylistEngine() {
    Shutdown();
}

bool PlaylistEngine::Initialize() {
    // Compute ACTUAL power-of-two SpscRingBuffer capacities so FramePool NEVER overflows on hot path!
    auto actual_ring_cap = [](size_t requested) -> size_t {
        size_t cap = 2;
        while (cap < requested + 1) cap <<= 1;
        return cap - 1;
    };
    size_t playout_cap = actual_ring_cap(static_cast<size_t>(std::max(8, config_.playout_ring_frames)));
    size_t failsafe_cap = actual_ring_cap(16);
    size_t capture_cap = capture_ring_.Capacity();
    // 2 decoder rings + failsafe loop ring + capture ring + ingest writer queue + hold/preview headroom
    size_t pool_size = playout_cap * 2 + failsafe_cap + capture_cap + 64;
    pool_ = FramePool::Create(config_.format, pool_size);

    slots_[0] = std::make_unique<DecoderSlot>(pool_, config_.format, static_cast<size_t>(std::max(8, config_.playout_ring_frames)));
    slots_[1] = std::make_unique<DecoderSlot>(pool_, config_.format, static_cast<size_t>(std::max(8, config_.playout_ring_frames)));
    failsafe_slot_ = std::make_unique<DecoderSlot>(pool_, config_.format, 16);

    preroll_stop_ = false;
    preroll_thread_ = std::thread(&PlaylistEngine::PrerollWorkerLoop, this);

    if (config_.auto_resume_state) {
        LoadState();
    }

    BC_LOG_INFO("PlaylistEngine", "Initialized (standard=" + config_.format.StandardName() +
                                  ", pool=" + std::to_string(pool_size) + " frames, clips_dir=" + config_.clips_directory + ")");
    return true;
}

void PlaylistEngine::Shutdown() {
    StopIngest();

    {
        std::lock_guard<std::mutex> lock(preroll_mutex_);
        preroll_stop_ = true;
    }
    preroll_cv_.notify_all();
    if (preroll_thread_.joinable()) {
        preroll_thread_.join();
    }

    SaveState();

    if (slots_[0]) slots_[0]->Unload();
    if (slots_[1]) slots_[1]->Unload();
    if (failsafe_slot_) failsafe_slot_->Unload();
    capture_ring_.Clear();
}

void PlaylistEngine::SetPreviewCallback(PreviewCallback cb) {
    std::lock_guard<std::mutex> lock(preview_cb_mutex_);
    preview_cb_ = std::move(cb);
}

void PlaylistEngine::SetOverlayCompositor(OverlayCompositor* compositor) {
    compositor_.store(compositor, std::memory_order_release);
}

std::string PlaylistEngine::GenerateItemId() {
    uint64_t n = id_counter_.fetch_add(1, std::memory_order_relaxed);
    return "ITEM-" + std::to_string(n);
}

int PlaylistEngine::FindItemIndexLocked(const std::string& item_id) const {
    for (size_t i = 0; i < playlist_.size(); ++i) {
        if (playlist_[i].id == item_id) return static_cast<int>(i);
    }
    return -1;
}

int PlaylistEngine::FindNextRunnableIndexLocked(int after_index) const {
    for (int i = after_index + 1; i < static_cast<int>(playlist_.size()); ++i) {
        if (playlist_[i].state != PlaylistItemState::Error) {
            return i;
        }
    }
    return -1;
}

void PlaylistEngine::RequestFailsafeSlotLoad() {
    if (config_.failsafe_clip_path.empty() || !failsafe_slot_ || failsafe_slot_->IsLoaded()) return;
    int64_t now_ms = std::chrono::duration_cast<std::chrono::milliseconds>(
                         std::chrono::steady_clock::now().time_since_epoch())
                         .count();
    std::unique_lock<std::mutex> lock(preroll_mutex_, std::try_to_lock);
    if (!lock.owns_lock()) return;
    if (failsafe_load_pending_) return;
    if (last_failsafe_retry_ms_ != 0 && (now_ms - last_failsafe_retry_ms_) < 15000) return;
    last_failsafe_retry_ms_ = now_ms;
    failsafe_unload_pending_ = false;
    failsafe_load_pending_ = true;
    preroll_cv_.notify_one();
}

void PlaylistEngine::RequestFailsafeSlotUnload() {
    failsafe_loop_active_.store(false, std::memory_order_relaxed);
    if (!failsafe_slot_ || !failsafe_slot_->IsLoaded()) return;
    std::unique_lock<std::mutex> lock(preroll_mutex_, std::try_to_lock);
    if (!lock.owns_lock()) return;
    failsafe_load_pending_ = false;
    failsafe_unload_pending_ = true;
    preroll_cv_.notify_one();
}

void PlaylistEngine::ResetWatchdogCounters() {
    consecutive_silent_frames_.store(0, std::memory_order_relaxed);
    consecutive_low_audio_frames_.store(0, std::memory_order_relaxed);
    silence_alarm_active_.store(false, std::memory_order_relaxed);
    consecutive_black_frames_.store(0, std::memory_order_relaxed);
    black_alarm_active_.store(false, std::memory_order_relaxed);
    consecutive_frozen_frames_.store(0, std::memory_order_relaxed);
    freeze_alarm_active_.store(false, std::memory_order_relaxed);
    consecutive_underrun_frames_.store(0, std::memory_order_relaxed);
    decode_stall_alarm_active_.store(false, std::memory_order_relaxed);
    has_prev_luma_samples_ = false;
}

void PlaylistEngine::PrerollWorkerLoop() {
    while (true) {
        PlaylistItem target;
        int slot_idx = 1;
        bool do_preroll = false;
        bool do_fs_load = false;
        bool do_fs_unload = false;
        {
            std::unique_lock<std::mutex> lock(preroll_mutex_);
            preroll_cv_.wait(lock, [this] {
                return preroll_stop_ || preroll_pending_ || failsafe_load_pending_ || failsafe_unload_pending_;
            });
            if (preroll_stop_) break;
            if (failsafe_unload_pending_) {
                do_fs_unload = true;
                failsafe_unload_pending_ = false;
            }
            if (failsafe_load_pending_) {
                do_fs_load = true;
                failsafe_load_pending_ = false;
            }
            if (preroll_pending_) {
                target = preroll_target_item_;
                slot_idx = preroll_target_slot_;
                preroll_pending_ = false;
                do_preroll = true;
            }
        }

        if (do_fs_unload && failsafe_slot_) {
            failsafe_slot_->Unload();
            failsafe_loop_active_.store(false, std::memory_order_relaxed);
            BC_LOG_INFO("Failsafe", "Failsafe intro loop slot unloaded.");
        }

        if (do_fs_load && failsafe_slot_ && !failsafe_slot_->IsLoaded() && !config_.failsafe_clip_path.empty()) {
            std::string fs_path = config_.failsafe_clip_path;
            std::filesystem::path fp = Utf8ToPath(fs_path);
            if (!fp.is_absolute() && !config_.clips_directory.empty()) {
                fp = Utf8ToPath(config_.clips_directory) / fp;
                fs_path = PathToUtf8(fp);
            }
            std::error_code ec;
            if (std::filesystem::exists(fp, ec)) {
                PlaylistItem fs_item;
                fs_item.id = "__FAILSAFE_INTRO__";
                fs_item.type = PlaylistItemType::Clip;
                fs_item.title = "FAILSAFE INTRO";
                fs_item.file_path = fs_path;
                fs_item.in_frame = 0;
                fs_item.out_frame = -1;
                fs_item.loop = true;
                std::string err;
                if (failsafe_slot_->Load(fs_item, &err)) {
                    BC_LOG_WARN("Failsafe", "FAILSAFE_INTRO_LOADED looping clip=" + fs_path);
                } else {
                    BC_LOG_WARN("Failsafe", "Failsafe intro clip failed to open (" + fs_path + "): " + err);
                }
            } else {
                BC_LOG_WARN("Failsafe", "Failsafe intro clip not found on disk: " + fs_path + " (using fallback slate)");
            }
        }

        if (do_preroll && target.type == PlaylistItemType::Clip) {
            std::string err;
            BC_LOG_INFO("PlaylistEngine", "Pre-rolling next clip into slot " + std::to_string(slot_idx) + ": " + target.title);
            if (!slots_[slot_idx]->Load(target, &err)) {
                BC_LOG_ERROR("PlaylistEngine", "Pre-roll failed for " + target.title + ": " + err);
                std::lock_guard<std::mutex> sl(state_mutex_);
                int idx = FindItemIndexLocked(target.id);
                if (idx >= 0) {
                    playlist_[idx].state = PlaylistItemState::Error;
                    playlist_[idx].error_message = err;
                    std::error_code ec;
                    playlist_[idx].file_missing = !std::filesystem::exists(Utf8ToPath(playlist_[idx].file_path), ec);
                    if (cued_index_ == idx) {
                        cued_index_ = -1;
                    }
                }
            }
        }
    }
}

void PlaylistEngine::TriggerPrerollNextLocked() {
    int next_idx = FindNextRunnableIndexLocked(active_index_);
    if (next_idx < 0) {
        cued_index_ = -1;
        return;
    }

    if (cued_index_ == next_idx && slots_[standby_slot_idx_]->ItemId() == playlist_[next_idx].id) {
        return; // Already cued
    }

    cued_index_ = next_idx;
    if (playlist_[next_idx].state != PlaylistItemState::OnAir) {
        playlist_[next_idx].state = PlaylistItemState::Cued;
    }

    if (playlist_[next_idx].type == PlaylistItemType::Clip) {
        std::lock_guard<std::mutex> pl(preroll_mutex_);
        preroll_target_item_ = playlist_[next_idx];
        preroll_target_slot_ = standby_slot_idx_;
        preroll_pending_ = true;
        preroll_cv_.notify_one();
    }
}

std::vector<PlaylistItem> PlaylistEngine::GetPlaylist() const {
    std::lock_guard<std::mutex> lock(state_mutex_);
    return playlist_;
}

std::string PlaylistEngine::AddClip(const std::string& file_path, int64_t in_frame, int64_t out_frame, bool loop, std::string* error_out) {
    return AddClipEx(file_path, "", in_frame, out_frame, loop, "", "", false, 0, -1, error_out);
}

std::string PlaylistEngine::AddClipEx(const std::string& file_path, const std::string& title_override,
                                      int64_t in_frame, int64_t out_frame, bool loop,
                                      const std::string& logo_file, const std::string& category,
                                      bool allow_missing, int64_t expected_duration_frames,
                                      int insert_index, std::string* error_out) {
    // Resolve relative filename inside clips_directory if not an absolute path (UTF-8 safe for Turkish chars)
    std::string resolved_path = file_path;
    if (!resolved_path.empty()) {
        std::filesystem::path fp = Utf8ToPath(resolved_path);
        if (!fp.is_absolute() && !config_.clips_directory.empty()) {
            resolved_path = PathToUtf8(Utf8ToPath(config_.clips_directory) / fp);
        }
    }

    ClipMetadata meta = MxfProbe::ProbeFile(resolved_path);
    PlaylistItem item;
    item.id = GenerateItemId();
    item.type = PlaylistItemType::Clip;
    item.file_path = resolved_path;
    item.loop = loop;
    item.logo_file = logo_file;
    item.category = category;

    if (!meta.valid) {
        if (!allow_missing) {
            if (error_out) *error_out = "Invalid media file: " + (meta.error.empty() ? resolved_path : meta.error);
            return "";
        }
        item.title = !title_override.empty() ? title_override : PathToUtf8(Utf8ToPath(resolved_path).filename());
        item.in_frame = std::max<int64_t>(0, in_frame);
        int64_t dur = std::max<int64_t>(0, expected_duration_frames);
        item.out_frame = (out_frame > item.in_frame) ? out_frame : (item.in_frame + dur);
        item.duration_frames = std::max<int64_t>(0, item.out_frame - item.in_frame);
        item.file_missing = true;
        item.error_message = meta.error.empty() ? "Dosya diskte bulunamadı" : meta.error;
        item.state = PlaylistItemState::Ready;
    } else {
        item.title = !title_override.empty() ? title_override : meta.file_name;
        item.in_frame = std::max<int64_t>(0, in_frame);
        item.out_frame = (out_frame > item.in_frame && out_frame <= meta.duration_frames) ? out_frame : meta.duration_frames;
        item.duration_frames = std::max<int64_t>(0, item.out_frame - item.in_frame);
        item.file_missing = false;
        if (!meta.broadcast_compliant && !meta.compliance_note.empty()) {
            item.warning_text = meta.compliance_note;
        }
        item.state = PlaylistItemState::Ready;
    }

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (insert_index >= 0 && insert_index <= static_cast<int>(playlist_.size())) {
            playlist_.insert(playlist_.begin() + insert_index, item);
            if (active_index_ >= insert_index) active_index_++;
            if (cued_index_ >= insert_index) cued_index_++;
        } else {
            playlist_.push_back(item);
        }
        if (transport_state_ == TransportState::Playing && cued_index_ < 0) {
            TriggerPrerollNextLocked();
        }
    }
    SaveState();
    BC_LOG_INFO("PlaylistEngine", "Added clip to rundown: " + item.title +
                                  " (" + std::to_string(item.duration_frames) + " frames" +
                                  (item.file_missing ? ", MISSING" : "") + ")");
    return item.id;
}

std::vector<std::string> PlaylistEngine::AddItemsBatch(const std::vector<BatchItemSpec>& specs) {
    std::vector<std::string> added_ids;
    if (specs.empty()) return added_ids;

    // Deduplicate disk probes across repeated clips (e.g. intros & ad spots) and skip FFmpeg on missing files
    std::unordered_map<std::string, ClipMetadata> probe_cache;
    std::vector<PlaylistItem> built_items;
    built_items.reserve(specs.size());
    added_ids.reserve(specs.size());

    for (const auto& spec : specs) {
        if (spec.is_live) {
            PlaylistItem item;
            item.id = GenerateItemId();
            item.type = PlaylistItemType::LiveSdi;
            item.title = spec.title.empty() ? "LIVE SDI IN" : spec.title;
            item.duration_frames = std::max<int64_t>(0, spec.expected_duration_frames);
            item.logo_file = spec.logo_file;
            item.category = spec.category;
            item.state = PlaylistItemState::Ready;
            added_ids.push_back(item.id);
            built_items.push_back(std::move(item));
            continue;
        }

        std::string resolved_path = spec.file_path;
        if (!resolved_path.empty()) {
            std::filesystem::path fp = Utf8ToPath(resolved_path);
            if (!fp.is_absolute() && !config_.clips_directory.empty()) {
                resolved_path = PathToUtf8(Utf8ToPath(config_.clips_directory) / fp);
            }
        }

        auto cache_it = probe_cache.find(resolved_path);
        if (cache_it == probe_cache.end()) {
            ClipMetadata meta;
            std::error_code ec;
            if (resolved_path.empty() || !std::filesystem::exists(Utf8ToPath(resolved_path), ec)) {
                meta.valid = false;
                meta.error = "Dosya diskte bulunamadı";
            } else {
                meta = MxfProbe::ProbeFile(resolved_path);
            }
            cache_it = probe_cache.emplace(resolved_path, std::move(meta)).first;
        }
        const ClipMetadata& meta = cache_it->second;

        PlaylistItem item;
        item.id = GenerateItemId();
        item.type = PlaylistItemType::Clip;
        item.file_path = resolved_path;
        item.start_mode = spec.start_mode.empty() ? "auto" : spec.start_mode;
        item.end_mode = spec.end_mode.empty() ? (spec.loop ? "loop" : "next") : spec.end_mode;
        item.loop = spec.loop || (item.end_mode == "loop");
        item.logo_file = spec.logo_file;
        item.category = spec.category;

        if (!meta.valid) {
            if (!spec.allow_missing) continue;
            item.title = !spec.title.empty() ? spec.title : PathToUtf8(Utf8ToPath(resolved_path).filename());
            item.in_frame = std::max<int64_t>(0, spec.in_frame);
            int64_t dur = std::max<int64_t>(0, spec.expected_duration_frames);
            item.out_frame = (spec.out_frame > item.in_frame) ? spec.out_frame : (item.in_frame + dur);
            item.duration_frames = std::max<int64_t>(0, item.out_frame - item.in_frame);
            item.file_missing = true;
            item.error_message = meta.error.empty() ? "Dosya diskte bulunamadı" : meta.error;
            item.state = PlaylistItemState::Ready;
        } else {
            item.title = !spec.title.empty() ? spec.title : meta.file_name;
            item.in_frame = std::max<int64_t>(0, spec.in_frame);
            item.out_frame = (spec.out_frame > item.in_frame && spec.out_frame <= meta.duration_frames)
                                 ? spec.out_frame
                                 : meta.duration_frames;
            item.duration_frames = std::max<int64_t>(0, item.out_frame - item.in_frame);
            item.file_missing = false;
            if (!meta.broadcast_compliant && !meta.compliance_note.empty()) {
                item.warning_text = meta.compliance_note;
            }
            item.state = PlaylistItemState::Ready;
        }

        added_ids.push_back(item.id);
        built_items.push_back(std::move(item));
    }

    if (!built_items.empty()) {
        std::lock_guard<std::mutex> lock(state_mutex_);
        for (auto& it : built_items) {
            playlist_.push_back(std::move(it));
        }
        if (transport_state_ == TransportState::Playing && cued_index_ < 0) {
            TriggerPrerollNextLocked();
        }
    }

    SaveState();
    BC_LOG_INFO("PlaylistEngine", "Batch added " + std::to_string(added_ids.size()) +
                                  " items to rundown (unique files probed=" + std::to_string(probe_cache.size()) + ").");
    return added_ids;
}

bool PlaylistEngine::UpdateItem(const std::string& item_id, const std::string* title,
                                const std::string* logo_file, const std::string* category,
                                const int64_t* in_frame, const int64_t* out_frame,
                                const bool* loop, std::string* error_out,
                                const std::string* start_mode,
                                const std::string* end_mode) {
    bool need_reload_standby = false;
    PlaylistItem updated_copy;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0) {
            if (error_out) *error_out = "Playlist item not found: " + item_id;
            return false;
        }
        auto& it = playlist_[idx];
        const int64_t old_in = it.in_frame;
        const int64_t old_out = it.out_frame;
        if (title) it.title = *title;
        if (logo_file) it.logo_file = *logo_file;
        if (category) it.category = *category;
        if (start_mode) it.start_mode = (*start_mode == "hold_first") ? "hold_first" : "auto";
        if (end_mode) {
            if (*end_mode == "hold_last" || *end_mode == "loop" || *end_mode == "stop")
                it.end_mode = *end_mode;
            else
                it.end_mode = "next";
            it.loop = (it.end_mode == "loop");
        }
        if (loop) {
            it.loop = *loop;
            if (!end_mode) {
                if (*loop) it.end_mode = "loop";
                else if (it.end_mode == "loop") it.end_mode = "next";
            }
        }
        if (in_frame) it.in_frame = std::max<int64_t>(0, *in_frame);
        if (out_frame) it.out_frame = *out_frame;
        if (it.out_frame > it.in_frame) {
            it.duration_frames = it.out_frame - it.in_frame;
        }

        // Apply live loop toggle immediately to active/standby decoder slot
        if (slots_[active_slot_idx_] && slots_[active_slot_idx_]->IsLoaded() && slots_[active_slot_idx_]->ItemId() == it.id) {
            slots_[active_slot_idx_]->SetLoop(it.loop);
        }
        if (slots_[standby_slot_idx_] && slots_[standby_slot_idx_]->IsLoaded() && slots_[standby_slot_idx_]->ItemId() == it.id) {
            slots_[standby_slot_idx_]->SetLoop(it.loop);
        }

        // If Trim In/Out changed on an item already pre-rolled in standby_slot (CUED / next),
        // invalidate and reload standby_slot immediately so it seeks to the exact new Trim In!
        if ((it.in_frame != old_in || it.out_frame != old_out) &&
            it.type == PlaylistItemType::Clip &&
            slots_[standby_slot_idx_] &&
            slots_[standby_slot_idx_]->IsLoaded() &&
            slots_[standby_slot_idx_]->ItemId() == it.id) {
            need_reload_standby = true;
            updated_copy = it;
        }
    }
    if (need_reload_standby) {
        std::string err;
        slots_[standby_slot_idx_]->Load(updated_copy, &err);
        BC_LOG_INFO("PlaylistEngine", "Reloaded pre-rolled standby slot after Trim update: " +
                                      updated_copy.title + " (in=" + std::to_string(updated_copy.in_frame) +
                                      ", out=" + std::to_string(updated_copy.out_frame) + ")");
    }
    SaveState();
    return true;
}

int PlaylistEngine::VerifyPlaylistFiles() {
    std::vector<PlaylistItem> snapshot = GetPlaylist();
    int missing_count = 0;
    std::unordered_map<std::string, ClipMetadata> probe_cache;

    for (auto& it : snapshot) {
        if (it.type != PlaylistItemType::Clip) continue;
        std::error_code ec;
        bool exists = !it.file_path.empty() && std::filesystem::exists(Utf8ToPath(it.file_path), ec);
        bool now_missing = !exists;
        std::string warn;
        std::string err_msg;
        int64_t probed_dur = it.duration_frames;
        int64_t probed_out = it.out_frame;

        if (!exists) {
            missing_count++;
            err_msg = "Dosya diskte yok: " + it.file_path;
        } else if (it.file_missing || it.duration_frames <= 0) {
            auto cit = probe_cache.find(it.file_path);
            if (cit == probe_cache.end()) {
                cit = probe_cache.emplace(it.file_path, MxfProbe::ProbeFile(it.file_path)).first;
            }
            const ClipMetadata& meta = cit->second;
            if (!meta.valid) {
                now_missing = true;
                missing_count++;
                err_msg = meta.error.empty() ? "Okunamayan dosya" : meta.error;
            } else {
                probed_out = (it.out_frame > it.in_frame && it.out_frame <= meta.duration_frames)
                                 ? it.out_frame
                                 : meta.duration_frames;
                probed_dur = std::max<int64_t>(0, probed_out - it.in_frame);
                if (!meta.broadcast_compliant && !meta.compliance_note.empty()) {
                    warn = meta.compliance_note;
                }
            }
        } else {
            warn = it.warning_text;
        }

        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = -1;
        for (size_t i = 0; i < playlist_.size(); ++i) {
            if (playlist_[i].id == it.id && playlist_[i].file_path == it.file_path) {
                idx = static_cast<int>(i);
                break;
            }
        }
        if (idx < 0) idx = FindItemIndexLocked(it.id);
        if (idx >= 0) {
            playlist_[idx].file_missing = now_missing;
            playlist_[idx].error_message = err_msg;
            playlist_[idx].warning_text = warn;
            playlist_[idx].duration_frames = probed_dur;
            playlist_[idx].out_frame = probed_out;
            if (!now_missing && playlist_[idx].state == PlaylistItemState::Error) {
                playlist_[idx].state = PlaylistItemState::Ready;
            }
        }
    }
    SaveState();
    return missing_count;
}

PlaylistEngine::ClipsCleanupReport PlaylistEngine::CleanupUnusedClips(
    const std::vector<std::string>& extra_protected_filenames,
    int min_age_hours,
    bool dry_run) {
    ClipsCleanupReport rep;
    rep.dry_run = dry_run;
    if (config_.clips_directory.empty()) return rep;

    const int safe_age_hours = std::clamp(min_age_hours, 1, 720);

    auto to_lower_ascii = [](std::string s) {
        std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) {
            return static_cast<char>(std::tolower(c));
        });
        return s;
    };
    auto base_filename_lower = [&](const std::string& p) -> std::string {
        if (p.empty()) return "";
        try {
            return to_lower_ascii(PathToUtf8(Utf8ToPath(p).filename()));
        } catch (...) {
            size_t pos = p.find_last_of("\\/");
            return to_lower_ascii(pos == std::string::npos ? p : p.substr(pos + 1));
        }
    };

    // Build strict protection set: ALL files in current rundown + failsafe clip + extra protected manifests (today/tomorrow)
    std::unordered_set<std::string> protected_set;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        for (const auto& it : playlist_) {
            if (!it.file_path.empty()) {
                protected_set.insert(base_filename_lower(it.file_path));
            }
        }
    }
    if (!config_.failsafe_clip_path.empty()) {
        protected_set.insert(base_filename_lower(config_.failsafe_clip_path));
    }
    for (const auto& fn : extra_protected_filenames) {
        std::string b = base_filename_lower(fn);
        if (!b.empty()) protected_set.insert(b);
    }

    auto is_channel_staple = [&](const std::string& lower_name) {
        return lower_name.find("semerkand_intro") != std::string::npos ||
               lower_name.find("way_intro") != std::string::npos ||
               lower_name.find("reklam_dini_") != std::string::npos ||
               lower_name.find("reklam_kulturel_") != std::string::npos ||
               lower_name.find("reklam_cocuk_") != std::string::npos ||
               lower_name.find("reklam_genel_") != std::string::npos ||
               lower_name.find("_jenerik") != std::string::npos;
    };

    const auto now_ft = std::filesystem::file_time_type::clock::now();
    const auto min_age = std::chrono::hours(safe_age_hours);

    std::error_code dir_ec;
    auto clips_root = Utf8ToPath(config_.clips_directory);
    if (!std::filesystem::exists(clips_root, dir_ec)) return rep;

    for (const auto& entry : std::filesystem::directory_iterator(clips_root, dir_ec)) {
        std::error_code ec;
        if (!entry.is_regular_file(ec)) continue;

        std::string fname = PathToUtf8(entry.path().filename());
        std::string lower_name = to_lower_ascii(fname);
        std::string ext = to_lower_ascii(PathToUtf8(entry.path().extension()));

        // Only clean media clip files; never touch .part/.tmp transfers, json, logs, etc.
        if (ext != ".mxf" && ext != ".mov" && ext != ".mp4" && ext != ".mpg" && ext != ".ts") {
            continue;
        }
        rep.total_scanned++;

        if (protected_set.count(lower_name) > 0 || is_channel_staple(lower_name)) {
            rep.protected_count++;
            continue;
        }

        auto mtime = entry.last_write_time(ec);
        if (!ec && (now_ft - mtime) < min_age) {
            rep.skipped_recent_count++;
            continue;
        }

        uint64_t fsize = entry.file_size(ec);
        if (ec) fsize = 0;

        rep.candidate_count++;
        rep.candidate_bytes += fsize;
        if (rep.sample_files.size() < 40) {
            rep.sample_files.push_back(fname);
        }

        if (!dry_run) {
            std::error_code rm_ec;
            if (std::filesystem::remove(entry.path(), rm_ec) && !rm_ec) {
                rep.deleted_count++;
                rep.freed_bytes += fsize;
            } else {
                rep.failed_count++;
            }
        }
    }

    BC_LOG_INFO("ClipsCleanup",
        std::string(dry_run ? "[DRY-RUN] " : "[CLEANED] ") +
        "dir=" + config_.clips_directory +
        " scanned=" + std::to_string(rep.total_scanned) +
        " protected=" + std::to_string(rep.protected_count) +
        " recent=" + std::to_string(rep.skipped_recent_count) +
        " candidates=" + std::to_string(rep.candidate_count) +
        " deleted=" + std::to_string(rep.deleted_count) +
        " freed_gb=" + std::to_string(static_cast<double>(dry_run ? rep.candidate_bytes : rep.freed_bytes) / (1024.0 * 1024.0 * 1024.0)));
    return rep;
}

void PlaylistEngine::ApplyItemLogoIfConfigured(const PlaylistItem& item) {
    if (item.logo_file.empty()) return;
    OverlayCompositor* comp = compositor_.load(std::memory_order_acquire);
    if (!comp) return;
    LogoOverlayConfig lc = comp->GetConfig().logo;
    if (item.logo_file == "OFF" || item.logo_file == "NONE" || item.logo_file == "-") {
        lc.enabled = false;
    } else {
        lc.file_path = item.logo_file;
        lc.enabled = true;
    }
    comp->SetLogoConfig(lc);
}

std::string PlaylistEngine::AddLiveItem(const std::string& title, int64_t duration_frames, int insert_index, const std::string& logo_file) {
    PlaylistItem item;
    item.id = GenerateItemId();
    item.type = PlaylistItemType::LiveSdi;
    item.title = title.empty() ? "LIVE SDI IN" : title;
    item.duration_frames = std::max<int64_t>(0, duration_frames);
    item.logo_file = logo_file;
    item.category = "CANLI";
    item.state = PlaylistItemState::Ready;

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (insert_index >= 0 && insert_index <= static_cast<int>(playlist_.size())) {
            playlist_.insert(playlist_.begin() + insert_index, item);
            if (active_index_ >= insert_index) active_index_++;
            if (cued_index_ >= insert_index) cued_index_++;
        } else {
            playlist_.push_back(item);
        }
        if (transport_state_ == TransportState::Playing && cued_index_ < 0) {
            TriggerPrerollNextLocked();
        }
    }
    SaveState();
    BC_LOG_INFO("PlaylistEngine", "Added LIVE SDI item: " + item.title);
    return item.id;
}

bool PlaylistEngine::RemoveItem(const std::string& item_id) {
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0) return false;
        if (idx == active_index_ && transport_state_ == TransportState::Playing) {
            return false; // Refuse to delete currently On-Air item
        }
        playlist_.erase(playlist_.begin() + idx);
        if (active_index_ > idx) active_index_--;
        if (cued_index_ == idx) {
            cued_index_ = -1;
            slots_[standby_slot_idx_]->Unload();
            TriggerPrerollNextLocked();
        } else if (cued_index_ > idx) {
            cued_index_--;
        }
    }
    SaveState();
    return true;
}

bool PlaylistEngine::MoveItem(const std::string& item_id, size_t to_index) {
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0 || to_index >= playlist_.size()) return false;
        if (idx == active_index_ && transport_state_ == TransportState::Playing) return false;

        std::string active_id = (active_index_ >= 0) ? playlist_[active_index_].id : "";
        PlaylistItem moved = std::move(playlist_[idx]);
        playlist_.erase(playlist_.begin() + idx);
        playlist_.insert(playlist_.begin() + static_cast<std::ptrdiff_t>(to_index), std::move(moved));

        if (!active_id.empty()) {
            active_index_ = FindItemIndexLocked(active_id);
        }
        cued_index_ = -1;
        if (transport_state_ == TransportState::Playing) {
            TriggerPrerollNextLocked();
        }
    }
    SaveState();
    return true;
}

void PlaylistEngine::ClearPlaylist() {
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (transport_state_ == TransportState::Playing && active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            PlaylistItem keep = playlist_[active_index_];
            playlist_.clear();
            playlist_.push_back(std::move(keep));
            active_index_ = 0;
            cued_index_ = -1;
            slots_[standby_slot_idx_]->Unload();
        } else {
            playlist_.clear();
            active_index_ = -1;
            cued_index_ = -1;
            transport_state_ = TransportState::Stopped;
            slots_[0]->Unload();
            slots_[1]->Unload();
        }
    }
    SaveState();
}

bool PlaylistEngine::CueItem(const std::string& item_id, std::string* error_out) {
    PlaylistItem item_copy;
    bool is_on_air = false;
    int target_slot = 0;

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0 || idx >= static_cast<int>(playlist_.size())) {
            if (error_out) *error_out = "Playlist item not found: " + item_id;
            return false;
        }
        is_on_air = (transport_state_ == TransportState::Playing || transport_state_ == TransportState::Paused);
        if (is_on_air && idx == active_index_) {
            if (error_out) *error_out = "Cannot CUE the item currently ON-AIR";
            return false;
        }
        item_copy = playlist_[idx];
        target_slot = is_on_air ? standby_slot_idx_ : active_slot_idx_;
    }

    // Load clip BEFORE mutating playlist state so a missing/corrupt file never breaks the active queue!
    if (item_copy.type == PlaylistItemType::Clip) {
        std::string err;
        if (!slots_[target_slot]->Load(item_copy, &err)) {
            if (error_out) *error_out = err;
            std::lock_guard<std::mutex> lock(state_mutex_);
            int idx = FindItemIndexLocked(item_id);
            if (idx >= 0) {
                playlist_[idx].file_missing = true;
                playlist_[idx].error_message = err;
            }
            return false;
        }
        for (int i = 0; i < 60 && slots_[target_slot]->BufferDepth() < 4 && !slots_[target_slot]->IsEof(); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    } else {
        slots_[target_slot]->Unload();
    }

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0) return false;

        // Clear any previously CUED item back to Ready so ONLY ONE item is cued as next!
        for (int i = 0; i < static_cast<int>(playlist_.size()); ++i) {
            if (playlist_[i].state == PlaylistItemState::Cued) {
                playlist_[i].state = PlaylistItemState::Ready;
            }
        }

        if (is_on_air) {
            cued_index_ = idx;
            playlist_[idx].state = PlaylistItemState::Cued;
            playlist_[idx].file_missing = false;
            playlist_[idx].error_message.clear();
        } else {
            active_index_ = idx;
            cued_index_ = -1;
            playlist_[idx].state = PlaylistItemState::Cued;
            playlist_[idx].file_missing = false;
            playlist_[idx].error_message.clear();
            transport_state_ = TransportState::Cued;
        }
    }

    BC_LOG_INFO("PlaylistEngine", std::string("CUED NEXT -> ") + item_copy.title);
    return true;
}

bool PlaylistEngine::CueHoldFirst(const std::string& item_id, std::string* error_out) {
    PlaylistItem target;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0 || idx >= static_cast<int>(playlist_.size())) {
            if (error_out) *error_out = "Item not found: " + item_id;
            return false;
        }
        target = playlist_[idx];
    }

    if (target.type != PlaylistItemType::Clip) {
        if (error_out) *error_out = "CueHoldFirst only applies to clips";
        return false;
    }

    std::string err;
    if (!slots_[standby_slot_idx_]->Load(target, &err)) {
        if (error_out) *error_out = err;
        return false;
    }
    for (int i = 0; i < 200 && slots_[standby_slot_idx_]->BufferDepth() < 1 && !slots_[standby_slot_idx_]->IsEof(); ++i) {
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }

    MediaFramePtr first_frame;
    slots_[standby_slot_idx_]->TryPopFrame(first_frame);

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0) return false;
        for (int i = 0; i < static_cast<int>(playlist_.size()); ++i) {
            if (playlist_[i].state == PlaylistItemState::OnAir || playlist_[i].state == PlaylistItemState::Cued) {
                playlist_[i].state = PlaylistItemState::Ready;
            }
        }
        active_index_ = idx;
        cued_index_ = -1;
        active_clip_played_frames_ = first_frame ? 1 : 0;
        active_live_elapsed_frames_ = 0;
        paused_hold_frame_ = first_frame;
        transport_state_ = TransportState::Paused;
        hold_state_ = "HOLD_FIRST";
        rundown_exhausted_failsafe_ = false;
        playlist_[active_index_].state = PlaylistItemState::OnAir;
        playlist_[active_index_].file_missing = false;
        playlist_[active_index_].error_message.clear();
        std::swap(active_slot_idx_, standby_slot_idx_);
        TriggerPrerollNextLocked();
    }

    ResetWatchdogCounters();
    RequestFailsafeSlotUnload();
    SaveState();
    BC_LOG_INFO("PlaylistEngine", "REJI HOLD_FIRST (Cued on frame 0): " + target.title);
    return true;
}

bool PlaylistEngine::Play(std::string* error_out) {
    PlaylistItem to_load;
    bool need_load = false;
    bool advance_from_hold_last = false;

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (transport_state_ == TransportState::Paused) {
            if (hold_state_ == "HOLD_LAST") {
                advance_from_hold_last = true;
            } else {
                transport_state_ = TransportState::Playing;
                hold_state_.clear();
                paused_hold_frame_.reset();
                BC_LOG_INFO("PlaylistEngine", "Resumed playback from pause/hold_first.");
                return true;
            }
        }
    }

    if (advance_from_hold_last) {
        return TakeNext(error_out);
    }

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (playlist_.empty()) {
            if (error_out) *error_out = "Playlist is empty";
            return false;
        }

        if (active_index_ < 0 || active_index_ >= static_cast<int>(playlist_.size())) {
            active_index_ = FindNextRunnableIndexLocked(-1);
        }
        if (active_index_ < 0) {
            if (error_out) *error_out = "No playable items in playlist";
            return false;
        }

        to_load = playlist_[active_index_];
        if (to_load.type == PlaylistItemType::Clip &&
            (!slots_[active_slot_idx_]->IsLoaded() || slots_[active_slot_idx_]->ItemId() != to_load.id)) {
            need_load = true;
        }
    }

    if (need_load) {
        std::string err;
        if (!slots_[active_slot_idx_]->Load(to_load, &err)) {
            if (error_out) *error_out = err;
            std::lock_guard<std::mutex> lock(state_mutex_);
            if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
                playlist_[active_index_].state = PlaylistItemState::Error;
                playlist_[active_index_].error_message = err;
            }
            return false;
        }
        // Pre-buffer wait (up to 1500ms) so first frame is immediately ready even on large MXF files
        for (int i = 0; i < 300 && slots_[active_slot_idx_]->BufferDepth() < 4 && !slots_[active_slot_idx_]->IsEof(); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    }

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        transport_state_ = TransportState::Playing;
        hold_state_.clear();
        rundown_exhausted_failsafe_ = false;
        active_clip_played_frames_ = 0;
        active_live_elapsed_frames_ = 0;
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            playlist_[active_index_].state = PlaylistItemState::OnAir;
        }
        TriggerPrerollNextLocked();
    }

    ResetWatchdogCounters();
    RequestFailsafeSlotUnload();
    SaveState();
    ApplyItemLogoIfConfigured(to_load);
    BC_LOG_INFO("PlaylistEngine", "ON AIR: " + to_load.title);
    return true;
}

void PlaylistEngine::Pause() {
    std::lock_guard<std::mutex> lock(state_mutex_);
    if (transport_state_ == TransportState::Playing) {
        transport_state_ = TransportState::Paused;
        ResetWatchdogCounters();
        BC_LOG_INFO("PlaylistEngine", "Transport PAUSED (frame hold).");
    }
}

void PlaylistEngine::Stop() {
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        transport_state_ = TransportState::Stopped;
        hold_state_.clear();
        rundown_exhausted_failsafe_ = false;
        paused_hold_frame_.reset();
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            playlist_[active_index_].state = PlaylistItemState::Ready;
        }
        active_clip_played_frames_ = 0;
        active_live_elapsed_frames_ = 0;
        cued_index_ = -1;
    }
    ResetWatchdogCounters();
    RequestFailsafeSlotUnload();
    slots_[0]->Unload();
    slots_[1]->Unload();
    BC_LOG_INFO("PlaylistEngine", "Transport STOPPED.");
}

void PlaylistEngine::AdvanceToNextOnAir(bool from_fault, const std::string& fault_reason) {
    PlaylistItem on_air_copy;
    bool enter_failsafe_loop = false;
    bool need_async_active_load = false;
    PlaylistItem async_active_item;
    int async_active_slot = 0;

    ResetWatchdogCounters();

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            if (from_fault) {
                playlist_[active_index_].state = PlaylistItemState::Error;
                playlist_[active_index_].error_message = fault_reason.empty() ? "Broadcast fault auto-skip" : fault_reason;
                BC_LOG_ERROR("VideoHealth",
                             "AUTO_SKIP_RECOVERY failed_clip=" + playlist_[active_index_].title +
                             " reason=" + playlist_[active_index_].error_message +
                             " played_frames=" + std::to_string(active_clip_played_frames_));
            } else {
                playlist_[active_index_].state = PlaylistItemState::Done;
                BC_LOG_INFO("ClipAudit",
                            "FINISHED clip=" + playlist_[active_index_].title +
                            " played_frames=" + std::to_string(active_clip_played_frames_) +
                            " underruns=" + std::to_string(underrun_frames_.load(std::memory_order_relaxed)) +
                            " audio_shortfalls=" + std::to_string(audio_shortfall_frames_.load(std::memory_order_relaxed)) +
                            " silence_frames=" + std::to_string(audio_silence_frames_.load(std::memory_order_relaxed)));
            }
        }

        int next_idx = -1;
        if (cued_index_ >= 0 && cued_index_ < static_cast<int>(playlist_.size()) &&
            playlist_[cued_index_].state != PlaylistItemState::Error) {
            next_idx = cued_index_;
        } else {
            next_idx = FindNextRunnableIndexLocked(active_index_);
        }

        if (next_idx < 0) {
            BC_LOG_WARN("PlaylistEngine", "End of rundown / no playable items left -> engaging FAILSAFE INTRO LOOP.");
            transport_state_ = TransportState::Stopped;
            rundown_exhausted_failsafe_ = true;
            active_index_ = -1;
            cued_index_ = -1;
            enter_failsafe_loop = true;
        } else {
            active_index_ = next_idx;
            cued_index_ = -1;
            active_clip_played_frames_ = 0;
            active_live_elapsed_frames_ = 0;
            rundown_exhausted_failsafe_ = false;
            playlist_[active_index_].state = PlaylistItemState::OnAir;
            on_air_copy = playlist_[active_index_];

            if (playlist_[active_index_].type == PlaylistItemType::Clip) {
                bool standby_matches = slots_[standby_slot_idx_]->IsLoaded() &&
                                       slots_[standby_slot_idx_]->ItemId() == playlist_[active_index_].id;
                // Atomic O(1) swap of active and standby decoder slots -> ZERO dropped frames!
                std::swap(active_slot_idx_, standby_slot_idx_);
                gapless_switches_.fetch_add(1, std::memory_order_relaxed);
                if (!standby_matches) {
                    need_async_active_load = true;
                    async_active_item = playlist_[active_index_];
                    async_active_slot = active_slot_idx_;
                }
            }

            BC_LOG_INFO("PlaylistEngine", std::string(from_fault ? "FAULT RECOVERY SWITCH -> ON AIR: " : "GAPLESS SWITCH -> ON AIR: ") +
                                          playlist_[active_index_].title);
            if (!need_async_active_load) {
                TriggerPrerollNextLocked();
            }
        }
    }

    if (enter_failsafe_loop) {
        RequestFailsafeSlotLoad();
        return;
    }

    if (need_async_active_load) {
        std::lock_guard<std::mutex> pl(preroll_mutex_);
        preroll_target_item_ = async_active_item;
        preroll_target_slot_ = async_active_slot;
        preroll_pending_ = true;
        preroll_cv_.notify_one();
    }

    ApplyItemLogoIfConfigured(on_air_copy);
}

bool PlaylistEngine::JumpToItem(const std::string& item_id, std::string* error_out) {
    PlaylistItem target;
    int target_idx = -1;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        target_idx = FindItemIndexLocked(item_id);
        if (target_idx < 0 || target_idx >= static_cast<int>(playlist_.size())) {
            if (error_out) *error_out = "Jump target item not found: " + item_id;
            return false;
        }
        target = playlist_[target_idx];
    }

    if (target.type == PlaylistItemType::Clip) {
        std::string err;
        if (!slots_[standby_slot_idx_]->Load(target, &err)) {
            if (error_out) *error_out = err;
            std::lock_guard<std::mutex> lock(state_mutex_);
            int idx = FindItemIndexLocked(item_id);
            if (idx >= 0) {
                playlist_[idx].state = PlaylistItemState::Error;
                playlist_[idx].error_message = err;
                playlist_[idx].file_missing = true;
            }
            return false;
        }
        for (int i = 0; i < 100 && slots_[standby_slot_idx_]->BufferDepth() < 4 && !slots_[standby_slot_idx_]->IsEof(); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    }

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        int idx = FindItemIndexLocked(item_id);
        if (idx < 0) return false;
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size()) && active_index_ != idx) {
            playlist_[active_index_].state = PlaylistItemState::Done;
        }
        for (int i = 0; i < static_cast<int>(playlist_.size()); ++i) {
            if (playlist_[i].state == PlaylistItemState::Cued) playlist_[i].state = PlaylistItemState::Ready;
        }
        active_index_ = idx;
        cued_index_ = -1;
        active_clip_played_frames_ = 0;
        active_live_elapsed_frames_ = 0;
        paused_hold_frame_.reset();
        transport_state_ = TransportState::Playing;
        hold_state_.clear();
        rundown_exhausted_failsafe_ = false;
        playlist_[active_index_].state = PlaylistItemState::OnAir;
        playlist_[active_index_].file_missing = false;
        playlist_[active_index_].error_message.clear();
        if (target.type == PlaylistItemType::Clip) {
            std::swap(active_slot_idx_, standby_slot_idx_);
            gapless_switches_.fetch_add(1, std::memory_order_relaxed);
        }
        TriggerPrerollNextLocked();
    }

    ResetWatchdogCounters();
    RequestFailsafeSlotUnload();
    SaveState();
    ApplyItemLogoIfConfigured(target);
    BC_LOG_INFO("PlaylistEngine", "JUMP -> ON AIR: " + target.title);
    return true;
}

bool PlaylistEngine::TakeNext(std::string* error_out) {
    int next_idx = -1;
    PlaylistItem next_item;
    bool need_sync_load = false;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        next_idx = (cued_index_ >= 0) ? cued_index_ : FindNextRunnableIndexLocked(active_index_);
        if (next_idx < 0 || next_idx >= static_cast<int>(playlist_.size())) {
            if (error_out) *error_out = "No next item in rundown";
            return false;
        }
        next_item = playlist_[next_idx];
        if (next_item.type == PlaylistItemType::Clip &&
            (!slots_[standby_slot_idx_]->IsLoaded() || slots_[standby_slot_idx_]->ItemId() != next_item.id)) {
            need_sync_load = true;
        }
    }

    if (need_sync_load) {
        std::string err;
        if (!slots_[standby_slot_idx_]->Load(next_item, &err)) {
            if (error_out) *error_out = err;
            return false;
        }
        for (int i = 0; i < 40 && slots_[standby_slot_idx_]->BufferDepth() < 3 && !slots_[standby_slot_idx_]->IsEof(); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    }

    AdvanceToNextOnAir();
    SaveState();
    return true;
}

void PlaylistEngine::SetLiveOverride(bool enabled) {
    std::lock_guard<std::mutex> lock(state_mutex_);
    live_override_ = enabled;
    BC_LOG_INFO("PlaylistEngine", std::string("LIVE SDI OVERRIDE: ") + (enabled ? "ENGAGED" : "RELEASED"));
}

void PlaylistEngine::SetEmergencySlate(bool enabled) {
    bool still_exhausted = false;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        emergency_slate_ = enabled;
        still_exhausted = rundown_exhausted_failsafe_;
    }
    if (enabled) {
        RequestFailsafeSlotLoad();
    } else if (!still_exhausted) {
        RequestFailsafeSlotUnload();
    }
    BC_LOG_WARN("PlaylistEngine", std::string("EMERGENCY SLATE: ") + (enabled ? "ENGAGED" : "RELEASED"));
}

bool PlaylistEngine::StartIngest(const std::string& source, const std::string& prefix, int segment_minutes, std::string* error_out) {
    MxfWriterConfig wcfg;
    wcfg.format = config_.format;
    wcfg.video_bitrate_bps = config_.ingest_video_bitrate_bps;
    wcfg.gop_size = config_.ingest_gop_size;
    wcfg.b_frames = config_.ingest_b_frames;
    wcfg.audio_channels = config_.ingest_audio_channels;
    wcfg.segment_minutes = (segment_minutes >= 0) ? segment_minutes : config_.ingest_segment_minutes;
    wcfg.output_directory = config_.recordings_directory;
    wcfg.file_prefix = prefix.empty() ? "INGEST" : prefix;
    wcfg.source_name = (source == "program") ? "program" : "sdi_in";

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        ingest_source_ = wcfg.source_name;
    }
    return mxf_writer_.Start(wcfg, error_out);
}

void PlaylistEngine::StopIngest() {
    mxf_writer_.Stop();
}

void PlaylistEngine::PushCapturedFrame(MediaFramePtr frame) {
    if (!frame) return;
    total_capture_frames_.fetch_add(1, std::memory_order_relaxed);

    {
        std::lock_guard<std::mutex> lock(latest_capture_mutex_);
        latest_capture_frame_ = frame;
        latest_sdi_in_tc_ = frame->timecode;
        latest_sdi_in_vu_ = frame->audio_peak_dbfs;
    }

    if (!capture_ring_.TryPush(frame)) {
        // Drop oldest frame to keep Live Pass-through latency bounded (TBC/frame-sync behavior)
        MediaFramePtr discard;
        capture_ring_.TryPop(discard);
        capture_ring_.TryPush(frame);
    }

    if (mxf_writer_.IsActive() && ingest_source_ == "sdi_in") {
        mxf_writer_.PushFrame(frame);
    }
}

MediaFramePtr PlaylistEngine::MakeFailsafeFrame(int64_t output_seq, const std::string& reason, bool allow_failsafe_clip) {
    const int fps = std::max(1, config_.format.fps_num / std::max(1, config_.format.fps_den));

    if (allow_failsafe_clip && !config_.failsafe_clip_path.empty() && failsafe_slot_) {
        if (failsafe_slot_->IsLoaded()) {
            MediaFramePtr fs_frame;
            if (failsafe_slot_->TryPopFrame(fs_frame) && fs_frame) {
                fs_frame->timecode = Timecode::FromFrameCount(output_seq, fps);
                fs_frame->frame_index = output_seq;
                fs_frame->source = FrameSource::FailsafeSlate;
                fs_frame->source_label = "FAILSAFE INTRO (" + reason + ")";
                failsafe_loop_active_.store(true, std::memory_order_relaxed);
                return fs_frame;
            }
        } else {
            RequestFailsafeSlotLoad();
        }
    }

    auto f = pool_->Acquire();
    f->timecode = Timecode::FromFrameCount(output_seq, fps);
    f->frame_index = output_seq;

    if (config_.failsafe_mode == "black") {
        FailsafeGenerator::FillBlack(*f);
    } else if (config_.failsafe_mode == "slate") {
        FailsafeGenerator::FillSlate(*f, "BROADCAST ENGINE - STANDBY", reason + "  TC " + f->timecode.ToString(), output_seq);
    } else {
        FailsafeGenerator::FillEbuColorBars(*f, config_.failsafe_tone_enabled, output_seq, reason + " " + f->timecode.ToString());
    }
    f->source_label = reason;
    if (allow_failsafe_clip) {
        failsafe_loop_active_.store(true, std::memory_order_relaxed);
    } else {
        failsafe_loop_active_.store(false, std::memory_order_relaxed);
    }
    return f;
}

void PlaylistEngine::AnalyzeVideoWatchdog(const MediaFramePtr& frame, bool is_playing_clip, bool is_playing_live,
                                          bool is_underrun_hold, bool audio_is_dead,
                                          bool& trigger_autoskip_out, std::string& skip_reason_out) {
    trigger_autoskip_out = false;
    skip_reason_out.clear();

    if (!frame || is_underrun_hold || (!is_playing_clip && !is_playing_live)) {
        return;
    }
    if (frame->format.pixel_format != PixelFormat::UYVY_8BIT || frame->video_data.empty()) {
        return;
    }

    const int w = frame->format.width;
    const int h = frame->format.height;
    const size_t stride = frame->format.video_line_stride();
    if (w < 64 || h < 64 || frame->video_data.size() < stride * static_cast<size_t>(h)) {
        return;
    }

    // Ultra-light 16x9 interior grid (144 Y bytes, ~0.003 ms, avoids corner logos/clock/bottom ticker)
    constexpr int kCols = 16;
    constexpr int kRows = 9;
    std::array<uint8_t, 144> cur_samples{};
    uint32_t sum_y = 0;
    uint8_t max_y = 0;
    int idx = 0;
    const uint8_t* data = frame->video_data.data();

    for (int r = 0; r < kRows; ++r) {
        int y = (h * (15 + r * 70 / (kRows - 1))) / 100;
        const uint8_t* row_ptr = data + static_cast<size_t>(y) * stride;
        for (int c = 0; c < kCols; ++c) {
            int x = ((w * (12 + c * 76 / (kCols - 1))) / 100) & ~1;
            uint8_t luma = row_ptr[static_cast<size_t>(x) * 2 + 1];
            cur_samples[idx++] = luma;
            sum_y += luma;
            if (luma > max_y) max_y = luma;
        }
    }

    const int fps = std::max(1, config_.format.fps_num / std::max(1, config_.format.fps_den));
    const uint64_t black_alarm_frames = static_cast<uint64_t>(std::max(1, config_.black_alarm_sec) * fps);
    const uint64_t black_skip_silent_frames = static_cast<uint64_t>(std::max(config_.black_alarm_sec + 1, config_.black_autoskip_sec) * fps);
    const uint64_t black_skip_audio_frames = static_cast<uint64_t>(std::max(config_.black_autoskip_sec + 1, config_.black_with_audio_autoskip_sec) * fps);
    const uint64_t freeze_alarm_frames = static_cast<uint64_t>(std::max(1, config_.freeze_alarm_sec) * fps);
    const uint64_t freeze_skip_frames = static_cast<uint64_t>(std::max(config_.freeze_alarm_sec + 1, config_.freeze_autoskip_sec) * fps);
    const uint64_t freeze_with_audio_warn_frames = static_cast<uint64_t>(std::max(15, config_.freeze_with_audio_warn_sec) * fps);

    // 1) Black screen check (Rec.709 limited-range black Y=16, full-range Y=0, noise margin <= 25)
    const bool is_black = (sum_y <= 144u * 19u) && (max_y <= 25u);
    if (is_black) {
        uint64_t bc = consecutive_black_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
        // Clear freeze counter while black so black doesn't double-report as freeze
        consecutive_frozen_frames_.store(0, std::memory_order_relaxed);
        freeze_alarm_active_.store(false, std::memory_order_relaxed);

        if (bc == black_alarm_frames && !black_alarm_active_.load(std::memory_order_relaxed)) {
            black_alarm_active_.store(true, std::memory_order_relaxed);
            BC_LOG_WARN("VideoHealth", "BLACK_SCREEN_DETECTED (>" + std::to_string(config_.black_alarm_sec) +
                                       "s, audio_dead=" + (audio_is_dead ? "true" : "false") +
                                       ") clip=" + frame->source_label + " tc=" + frame->timecode.ToString());
        }
        const uint64_t eff_black_skip = audio_is_dead ? black_skip_silent_frames : black_skip_audio_frames;
        if (is_playing_clip && config_.auto_skip_on_fault && bc >= eff_black_skip) {
            int skip_sec = audio_is_dead ? config_.black_autoskip_sec : config_.black_with_audio_autoskip_sec;
            trigger_autoskip_out = true;
            skip_reason_out = "Siyah ekran (" + std::to_string(skip_sec) + " sn) — otomatik atlandi";
            BC_LOG_ERROR("VideoHealth", "BLACK_SCREEN_AUTO_SKIP (>" + std::to_string(skip_sec) +
                                        "s) clip=" + frame->source_label + " tc=" + frame->timecode.ToString());
        }
    } else {
        if (black_alarm_active_.exchange(false, std::memory_order_relaxed)) {
            BC_LOG_INFO("VideoHealth", "BLACK_SCREEN_CLEARED clip=" + frame->source_label);
        }
        consecutive_black_frames_.store(0, std::memory_order_relaxed);

        // 2) Audio-correlated Freeze Frame check:
        //    - Exact/near-exact static frame (0 changed pts, max diff <= 2)
        //    - If audio is DEAD: alarm at 8s, auto-skip at 15s (true frozen/corrupt clip)
        //    - If audio is ALIVE (slide/narration/ayet-hadis/poster clip): NEVER auto-skip! Only soft MCR warning at 60s.
        if (has_prev_luma_samples_) {
            int changed_pts = 0;
            int max_diff = 0;
            for (int i = 0; i < 144; ++i) {
                int diff = std::abs(static_cast<int>(cur_samples[i]) - static_cast<int>(prev_luma_samples_[i]));
                if (diff > max_diff) max_diff = diff;
                if (diff > 2) changed_pts++;
            }
            const bool is_frozen = (changed_pts == 0 && max_diff <= 2);
            if (is_frozen) {
                uint64_t fc = consecutive_frozen_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
                if (audio_is_dead) {
                    if (fc >= freeze_alarm_frames && !freeze_alarm_active_.load(std::memory_order_relaxed)) {
                        freeze_alarm_active_.store(true, std::memory_order_relaxed);
                        BC_LOG_WARN("VideoHealth", "FREEZE_FRAME_DETECTED (>" + std::to_string(config_.freeze_alarm_sec) +
                                                   "s + silent audio) clip=" + frame->source_label + " tc=" + frame->timecode.ToString());
                    }
                    if (is_playing_clip && config_.auto_skip_on_fault && fc >= freeze_skip_frames) {
                        trigger_autoskip_out = true;
                        skip_reason_out = "Goruntu donmasi + sessizlik (" + std::to_string(config_.freeze_autoskip_sec) + " sn) — otomatik atlandi";
                        BC_LOG_ERROR("VideoHealth", "FREEZE_FRAME_AUTO_SKIP (>" + std::to_string(config_.freeze_autoskip_sec) +
                                                    "s + silent audio) clip=" + frame->source_label + " tc=" + frame->timecode.ToString());
                    }
                } else {
                    // Audio is actively playing (slide/narration clip) -> NEVER auto-skip!
                    if (fc >= freeze_with_audio_warn_frames && !freeze_alarm_active_.load(std::memory_order_relaxed)) {
                        freeze_alarm_active_.store(true, std::memory_order_relaxed);
                        BC_LOG_WARN("VideoHealth", "STATIC_IMAGE_WITH_AUDIO (>" + std::to_string(config_.freeze_with_audio_warn_sec) +
                                                   "s, auto-skip disabled while audio alive) clip=" + frame->source_label +
                                                   " tc=" + frame->timecode.ToString());
                    } else if (fc < freeze_with_audio_warn_frames && freeze_alarm_active_.load(std::memory_order_relaxed)) {
                        freeze_alarm_active_.store(false, std::memory_order_relaxed);
                    }
                }
            } else {
                if (freeze_alarm_active_.exchange(false, std::memory_order_relaxed)) {
                    BC_LOG_INFO("VideoHealth", "FREEZE_FRAME_CLEARED clip=" + frame->source_label);
                }
                consecutive_frozen_frames_.store(0, std::memory_order_relaxed);
            }
        }
    }

    prev_luma_samples_ = cur_samples;
    has_prev_luma_samples_ = true;
}

MediaFramePtr PlaylistEngine::MakeHoldOrBlackFrame(int64_t output_seq, const MediaFramePtr& hold_src, const std::string& reason) {
    auto f = pool_->Acquire();
    f->timecode = Timecode::FromFrameCount(output_seq, config_.format.fps_num / std::max(1, config_.format.fps_den));
    f->frame_index = output_seq;
    if (hold_src && hold_src->video_data.size() == f->video_data.size()) {
        // Hold last clean on-air video frame with SILENT audio (zero color-bar flash, zero audio buzz)
        std::memcpy(f->video_data.data(), hold_src->video_data.data(), f->video_data.size());
        std::memset(f->audio_data.data(), 0, f->audio_data.size() * sizeof(int32_t));
        f->audio_samples = f->format.samples_per_frame;
        f->audio_peak_dbfs.fill(-96.0f);
        f->source = hold_src->source;
        f->source_label = reason;
    } else {
        FailsafeGenerator::FillBlack(*f);
        f->source_label = reason;
    }
    return f;
}

MediaFramePtr PlaylistEngine::PullProgramFrame(int64_t output_seq) {
    MediaFramePtr out_frame;

    bool is_emergency = false;
    bool is_live_override = false;
    bool is_rundown_failsafe = false;
    TransportState tstate = TransportState::Stopped;
    bool current_is_live_item = false;
    int64_t current_live_dur = 0;
    bool is_underrun_hold = false;
    bool trigger_fault_autoskip = false;
    std::string fault_autoskip_reason;

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        is_emergency = emergency_slate_;
        is_live_override = live_override_;
        is_rundown_failsafe = rundown_exhausted_failsafe_;
        tstate = transport_state_;
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            current_is_live_item = (playlist_[active_index_].type == PlaylistItemType::LiveSdi);
            current_live_dur = playlist_[active_index_].duration_frames;
        }
    }

    if (is_emergency) {
        out_frame = MakeFailsafeFrame(output_seq, "EMERGENCY SLATE", true);
    } else if (is_live_override || (tstate == TransportState::Playing && current_is_live_item)) {
        MediaFramePtr cap;
        if (!capture_ring_.TryPop(cap)) {
            std::lock_guard<std::mutex> cl(latest_capture_mutex_);
            cap = latest_capture_frame_;
        }
        if (cap) {
            out_frame = cap;
            out_frame->source = FrameSource::LiveSdi;
            failsafe_loop_active_.store(false, std::memory_order_relaxed);
        } else {
            out_frame = MakeFailsafeFrame(output_seq, "NO SDI INPUT SIGNAL", true);
        }

        if (!is_live_override && current_is_live_item && current_live_dur > 0) {
            bool done = false;
            {
                std::lock_guard<std::mutex> lock(state_mutex_);
                active_live_elapsed_frames_++;
                if (active_live_elapsed_frames_ >= current_live_dur) done = true;
            }
            if (done) AdvanceToNextOnAir();
        }
    } else if (tstate == TransportState::Paused) {
        MediaFramePtr hold;
        {
            std::lock_guard<std::mutex> lock(state_mutex_);
            hold = paused_hold_frame_;
        }
        failsafe_loop_active_.store(false, std::memory_order_relaxed);
        out_frame = MakeHoldOrBlackFrame(output_seq, hold, "PAUSED");
    } else if (tstate == TransportState::Playing) {
        failsafe_loop_active_.store(false, std::memory_order_relaxed);
        DecoderSlot* active = slots_[active_slot_idx_].get();
        if (active->TryPopFrame(out_frame)) {
            if (decode_stall_alarm_active_.exchange(false, std::memory_order_relaxed)) {
                BC_LOG_INFO("VideoHealth", "DECODE_STALL_CLEARED clip=" + out_frame->source_label);
            }
            consecutive_underrun_frames_.store(0, std::memory_order_relaxed);
            {
                std::lock_guard<std::mutex> lock(state_mutex_);
                active_clip_played_frames_++;
                paused_hold_frame_ = out_frame;
                int64_t rem = active->RemainingFrames(active_clip_played_frames_);
                if (rem >= 0 && rem <= config_.preroll_frames && cued_index_ < 0) {
                    TriggerPrerollNextLocked();
                }
            }
        } else if (active->IsEof()) {
            // Check Reji end_mode (hold_last / stop) before advancing to next item!
            std::string cur_end_mode = "next";
            std::string cur_title;
            {
                std::lock_guard<std::mutex> lock(state_mutex_);
                if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
                    cur_end_mode = playlist_[active_index_].end_mode;
                    cur_title = playlist_[active_index_].title;
                }
            }

            if (cur_end_mode == "hold_last") {
                MediaFramePtr hold;
                {
                    std::lock_guard<std::mutex> lock(state_mutex_);
                    transport_state_ = TransportState::Paused;
                    hold_state_ = "HOLD_LAST";
                    hold = paused_hold_frame_;
                }
                ResetWatchdogCounters();
                BC_LOG_INFO("PlaylistEngine", "REJI HOLD_LAST (frozen on last frame): " + cur_title);
                out_frame = MakeHoldOrBlackFrame(output_seq, hold, "HOLD LAST FRAME");
            } else if (cur_end_mode == "stop") {
                {
                    std::lock_guard<std::mutex> lock(state_mutex_);
                    if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
                        playlist_[active_index_].state = PlaylistItemState::Done;
                    }
                    transport_state_ = TransportState::Stopped;
                    hold_state_.clear();
                    rundown_exhausted_failsafe_ = false;
                    paused_hold_frame_.reset();
                }
                ResetWatchdogCounters();
                BC_LOG_INFO("PlaylistEngine", "REJI END STOP: " + cur_title);
                out_frame = MakeFailsafeFrame(output_seq, "END STOP", false);
            } else {
                // Exact frame boundary reached -> switch atomically to standby slot!
                AdvanceToNextOnAir();
                bool still_playing = false;
                bool next_is_live = false;
                bool next_hold_first = false;
                std::string next_title;
                MediaFramePtr hold;
                {
                    std::lock_guard<std::mutex> lock(state_mutex_);
                    still_playing = (transport_state_ == TransportState::Playing);
                    if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
                        next_is_live = (playlist_[active_index_].type == PlaylistItemType::LiveSdi);
                        next_hold_first = (!next_is_live && playlist_[active_index_].start_mode == "hold_first");
                        next_title = playlist_[active_index_].title;
                    }
                    hold = paused_hold_frame_;
                }
                if (!still_playing) {
                    out_frame = MakeFailsafeFrame(output_seq, "RUNDOWN STANDBY", true);
                } else if (next_is_live) {
                    MediaFramePtr cap;
                    if (!capture_ring_.TryPop(cap)) {
                        std::lock_guard<std::mutex> cl(latest_capture_mutex_);
                        cap = latest_capture_frame_;
                    }
                    out_frame = cap ? cap : MakeHoldOrBlackFrame(output_seq, hold, "LIVE TRANSITION");
                } else {
                    DecoderSlot* new_active = slots_[active_slot_idx_].get();
                    if (new_active->TryPopFrame(out_frame)) {
                        std::lock_guard<std::mutex> lock(state_mutex_);
                        active_clip_played_frames_ = 1;
                        paused_hold_frame_ = out_frame;
                        if (next_hold_first) {
                            transport_state_ = TransportState::Paused;
                            hold_state_ = "HOLD_FIRST";
                        }
                    } else {
                        // Next clip is still buffering frame 0 -> hold last clean frame (NEVER flash color bars!)
                        out_frame = MakeHoldOrBlackFrame(output_seq, hold, "CLIP TRANSITION HOLD");
                    }
                    if (next_hold_first) {
                        BC_LOG_INFO("PlaylistEngine", "REJI AUTO HOLD_FIRST on transition: " + next_title);
                    }
                }
            }
        } else {
            // Brief decode stall / underrun protection: never freeze hardware DMA and NEVER flash color bars!
            is_underrun_hold = true;
            uint64_t ucount = underrun_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
            uint64_t cur_stall = consecutive_underrun_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
            const int fps = std::max(1, config_.format.fps_num / std::max(1, config_.format.fps_den));
            const uint64_t stall_alarm_frames = static_cast<uint64_t>(std::max(5, (config_.decode_stall_alarm_ms * fps) / 1000));
            const uint64_t stall_skip_frames = static_cast<uint64_t>(std::max(static_cast<int>(stall_alarm_frames) + 5,
                                                                              (config_.decode_stall_autoskip_ms * fps) / 1000));

            if (ucount <= 10 || (ucount % 25) == 0) {
                BC_LOG_WARN("VideoHealth", "PLAYOUT_UNDERRUN total=" + std::to_string(ucount) +
                                           " consec=" + std::to_string(cur_stall) +
                                           " buf=" + std::to_string(active->BufferDepth()) + "/" +
                                           std::to_string(active->BufferCapacity()));
            }
            if (cur_stall == stall_alarm_frames && !decode_stall_alarm_active_.load(std::memory_order_relaxed)) {
                decode_stall_alarm_active_.store(true, std::memory_order_relaxed);
                BC_LOG_WARN("VideoHealth", "DECODE_STALL_DETECTED consec_frames=" + std::to_string(cur_stall));
            }
            if (config_.auto_skip_on_fault && cur_stall >= stall_skip_frames) {
                trigger_fault_autoskip = true;
                fault_autoskip_reason = "Dekoder kilitlendi (" + std::to_string(config_.decode_stall_autoskip_ms) + " ms) — otomatik atlandi";
                BC_LOG_ERROR("VideoHealth", "DECODE_STALL_AUTO_SKIP consec_frames=" + std::to_string(cur_stall));
            }

            MediaFramePtr hold;
            {
                std::lock_guard<std::mutex> lock(state_mutex_);
                hold = paused_hold_frame_;
            }
            out_frame = MakeHoldOrBlackFrame(output_seq, hold, "BUFFER UNDERRUN HOLD");
        }
    } else if (is_rundown_failsafe) {
        out_frame = MakeFailsafeFrame(output_seq, "RUNDOWN FAILSAFE INTRO", true);
    } else {
        out_frame = MakeFailsafeFrame(output_seq, "STANDBY", false);
    }

    total_program_frames_.fetch_add(1, std::memory_order_relaxed);

    // 1) Real-time audio health & silence tracking (computed FIRST so video watchdog knows whether audio is alive!)
    bool audio_is_dead = false;
    if ((out_frame->source == FrameSource::FileClip || out_frame->source == FrameSource::LiveSdi) && !is_underrun_hold) {
        if (out_frame->source == FrameSource::FileClip && out_frame->audio_shortfall) {
            uint64_t sc = audio_shortfall_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
            if (sc <= 10 || (sc % 25) == 0) {
                BC_LOG_WARN("AudioHealth", "AUDIO_SAMPLE_SHORTFALL total=" + std::to_string(sc) +
                                           " clip=" + out_frame->source_label +
                                           " tc=" + out_frame->timecode.ToString());
            }
        }

        float max_db = -96.0f;
        for (int c = 0; c < std::min(8, out_frame->format.audio_channels); ++c) {
            if (out_frame->audio_peak_dbfs[c] > max_db) max_db = out_frame->audio_peak_dbfs[c];
        }
        if (out_frame->source == FrameSource::FileClip && max_db >= -0.5f) {
            audio_clip_frames_.fetch_add(1, std::memory_order_relaxed);
        }

        const int fps = std::max(1, config_.format.fps_num / std::max(1, config_.format.fps_den));
        // Sustained dead audio (< -58 dBFS for >= 5s) used to distinguish real frozen/dead clips from static-slide voiceover clips
        if (max_db < -58.0f) {
            uint64_t lc = consecutive_low_audio_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
            audio_is_dead = (lc >= static_cast<uint64_t>(5 * fps));
        } else {
            consecutive_low_audio_frames_.store(0, std::memory_order_relaxed);
            audio_is_dead = false;
        }

        const uint64_t silence_alarm_frames = static_cast<uint64_t>(std::max(1, config_.silence_alarm_sec) * fps);
        if (out_frame->source == FrameSource::FileClip) {
            if (max_db < -72.0f) {
                audio_silence_frames_.fetch_add(1, std::memory_order_relaxed);
                uint64_t sc = consecutive_silent_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
                if (sc == silence_alarm_frames && !silence_alarm_active_.load(std::memory_order_relaxed)) {
                    silence_alarm_active_.store(true, std::memory_order_relaxed);
                    BC_LOG_WARN("AudioHealth", "AUDIO_SILENCE_DETECTED (>" + std::to_string(config_.silence_alarm_sec) +
                                               "s below -72 dBFS) clip=" +
                                               out_frame->source_label + " tc=" + out_frame->timecode.ToString());
                }
            } else {
                if (silence_alarm_active_.exchange(false, std::memory_order_relaxed)) {
                    BC_LOG_INFO("AudioHealth", "AUDIO_SILENCE_CLEARED peak=" + std::to_string(static_cast<int>(max_db)) + " dBFS");
                }
                consecutive_silent_frames_.store(0, std::memory_order_relaxed);
            }
        }
    }

    // 2) Real-time audio-correlated video watchdog (Black Screen & Freeze Frame — < 0.005 ms, zero allocations)
    if (!trigger_fault_autoskip && !is_emergency && tstate == TransportState::Playing) {
        bool video_skip = false;
        std::string video_skip_reason;
        AnalyzeVideoWatchdog(out_frame,
                             out_frame->source == FrameSource::FileClip,
                             out_frame->source == FrameSource::LiveSdi,
                             is_underrun_hold,
                             audio_is_dead,
                             video_skip,
                             video_skip_reason);
        if (video_skip) {
            trigger_fault_autoskip = true;
            fault_autoskip_reason = video_skip_reason;
        }
    }

    // 3) Execute Self-Healing Auto-Skip if faulty FileClip exceeded threshold
    if (trigger_fault_autoskip) {
        auto_skip_count_.fetch_add(1, std::memory_order_relaxed);
        AdvanceToNextOnAir(true, fault_autoskip_reason);
    }

    {
        std::lock_guard<std::mutex> tl(telemetry_mutex_);
        last_program_tc_ = out_frame->timecode;
        last_active_source_ = out_frame->source;
        last_program_vu_ = out_frame->audio_peak_dbfs;
        if (out_frame->decode_ms > 0.0) {
            decode_ms_sum_ += out_frame->decode_ms;
            decode_ms_count_++;
            if (out_frame->decode_ms > max_decode_ms_) max_decode_ms_ = out_frame->decode_ms;
        }
    }

    // Broadcast CG Overlay Compositor (Video -> HTML -> Logo -> Clock)
    if (OverlayCompositor* comp = compositor_.load(std::memory_order_acquire)) {
        if (comp->HasActiveOverlay()) {
            // Never mutate shared hold/capture frames in-place so pause/live hold stays clean
            if (out_frame.use_count() > 1) {
                auto copy = pool_->Acquire();
                copy->frame_index = out_frame->frame_index;
                copy->timecode = out_frame->timecode;
                copy->source = out_frame->source;
                copy->source_label = out_frame->source_label;
                copy->audio_samples = out_frame->audio_samples;
                copy->audio_shortfall = out_frame->audio_shortfall;
                copy->audio_peak_dbfs = out_frame->audio_peak_dbfs;
                copy->decode_ms = out_frame->decode_ms;
                if (copy->video_data.size() == out_frame->video_data.size()) {
                    std::memcpy(copy->video_data.data(), out_frame->video_data.data(), out_frame->video_data.size());
                }
                if (copy->audio_data.size() == out_frame->audio_data.size()) {
                    std::memcpy(copy->audio_data.data(), out_frame->audio_data.data(),
                                out_frame->audio_data.size() * sizeof(int32_t));
                }
                out_frame = std::move(copy);
            }
            comp->CompositeInPlace(*out_frame);
        }
    }

    // Program Aircheck / Compliance MXF Recording tap
    if (mxf_writer_.IsActive() && ingest_source_ == "program") {
        mxf_writer_.PushFrame(out_frame);
    }

    // Live UI Preview Shared Memory tap
    PreviewCallback cb;
    {
        std::lock_guard<std::mutex> pl(preview_cb_mutex_);
        cb = preview_cb_;
    }
    if (cb) {
        MediaFramePtr latest_cap;
        {
            std::lock_guard<std::mutex> cl(latest_capture_mutex_);
            latest_cap = latest_capture_frame_;
        }
        cb(out_frame, latest_cap);
    }

    return out_frame;
}

EngineTelemetry PlaylistEngine::GetTelemetry() const {
    EngineTelemetry t;
    t.node_id = config_.node_id;
    t.role = config_.role;
    t.video_standard = config_.format.StandardName();

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        t.transport_state = transport_state_;
        t.hold_state = hold_state_;
        t.live_override = live_override_;
        t.emergency_slate = emergency_slate_;

        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            const auto& item = playlist_[active_index_];
            t.active_item_id = item.id;
            t.active_item_title = item.title;
            if (item.type == PlaylistItemType::Clip) {
                t.clip_current_frame = active_clip_played_frames_;
                t.clip_total_frames = std::max(item.duration_frames, slots_[active_slot_idx_]->TotalFrames());
                t.clip_remaining_frames = std::max<int64_t>(0, t.clip_total_frames - t.clip_current_frame);
            } else {
                t.clip_current_frame = active_live_elapsed_frames_;
                t.clip_total_frames = item.duration_frames;
                t.clip_remaining_frames = (item.duration_frames > 0) ? std::max<int64_t>(0, item.duration_frames - active_live_elapsed_frames_) : 0;
            }
        }

        if (cued_index_ >= 0 && cued_index_ < static_cast<int>(playlist_.size())) {
            t.cued_item_id = playlist_[cued_index_].id;
            t.cued_item_title = playlist_[cued_index_].title;
        }
    }

    {
        std::lock_guard<std::mutex> tl(telemetry_mutex_);
        t.program_tc = last_program_tc_;
        t.active_source = last_active_source_;
        t.program_vu_dbfs = last_program_vu_;
        t.avg_decode_ms = (decode_ms_count_ > 0) ? (decode_ms_sum_ / static_cast<double>(decode_ms_count_)) : 0.0;
        t.max_decode_ms = max_decode_ms_;
    }

    {
        std::lock_guard<std::mutex> cl(latest_capture_mutex_);
        t.sdi_in_tc = latest_sdi_in_tc_;
        t.sdi_in_vu_dbfs = latest_sdi_in_vu_;
    }

    t.total_program_frames = total_program_frames_.load(std::memory_order_relaxed);
    t.total_capture_frames = total_capture_frames_.load(std::memory_order_relaxed);
    t.underrun_frames = underrun_frames_.load(std::memory_order_relaxed);
    t.gapless_switches = gapless_switches_.load(std::memory_order_relaxed);
    t.audio_shortfall_frames = audio_shortfall_frames_.load(std::memory_order_relaxed);
    t.audio_silence_frames = audio_silence_frames_.load(std::memory_order_relaxed);
    t.audio_clip_frames = audio_clip_frames_.load(std::memory_order_relaxed);
    if (slots_[active_slot_idx_]) {
        t.playout_buffer_depth = slots_[active_slot_idx_]->BufferDepth();
        t.playout_buffer_capacity = slots_[active_slot_idx_]->BufferCapacity();
    }
    t.capture_buffer_depth = capture_ring_.Size();
    if (pool_) {
        t.frame_pool_in_use = pool_->InUse();
        t.frame_pool_capacity = pool_->Capacity();
        t.frame_pool_overflows = pool_->OverflowAllocations();
    }
    t.ingest = mxf_writer_.GetStatus();

    const double fps = static_cast<double>(std::max(1, config_.format.fps_num)) /
                       static_cast<double>(std::max(1, config_.format.fps_den));
    t.black_alarm_active = black_alarm_active_.load(std::memory_order_relaxed);
    t.black_screen_sec = static_cast<double>(consecutive_black_frames_.load(std::memory_order_relaxed)) / fps;
    t.freeze_alarm_active = freeze_alarm_active_.load(std::memory_order_relaxed);
    t.freeze_frame_sec = static_cast<double>(consecutive_frozen_frames_.load(std::memory_order_relaxed)) / fps;
    t.decode_stall_alarm_active = decode_stall_alarm_active_.load(std::memory_order_relaxed);
    t.decode_stall_sec = static_cast<double>(consecutive_underrun_frames_.load(std::memory_order_relaxed)) / fps;
    t.silence_alarm_active = silence_alarm_active_.load(std::memory_order_relaxed);
    t.audio_silence_sec = static_cast<double>(consecutive_silent_frames_.load(std::memory_order_relaxed)) / fps;
    t.failsafe_loop_active = failsafe_loop_active_.load(std::memory_order_relaxed);
    t.failsafe_clip_path = config_.failsafe_clip_path;
    t.auto_skip_count = auto_skip_count_.load(std::memory_order_relaxed);

    if (t.decode_stall_alarm_active) {
        t.active_alarm_code = "DECODE_STALL";
        t.active_alarm_message = "DEKODER KILITLENMESI / BUFFER DURDU";
    } else if (t.black_alarm_active) {
        t.active_alarm_code = "BLACK_SCREEN";
        t.active_alarm_message = "YAYINDA SIYAH EKRAN ALGILANDI";
    } else if (t.freeze_alarm_active) {
        t.active_alarm_code = "FREEZE_FRAME";
        t.active_alarm_message = "YAYIN GORUNTUSU DONDU";
    } else if (t.failsafe_loop_active) {
        t.active_alarm_code = "FAILSAFE_LOOP";
        t.active_alarm_message = "ACIL DOLGU (INTRO) YAYINDA";
    } else if (t.silence_alarm_active) {
        t.active_alarm_code = "AUDIO_SILENCE";
        t.active_alarm_message = "YAYIN SESI KESILDI (SESSIZLIK)";
    }

    return t;
}

void PlaylistEngine::UpdateRuntimeConfig(const EngineConfig& cfg) {
    bool clip_changed = false;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        clip_changed = (config_.failsafe_clip_path != cfg.failsafe_clip_path);
        config_.node_id = cfg.node_id;
        config_.role = cfg.role;
        config_.failsafe_mode = cfg.failsafe_mode;
        config_.failsafe_clip_path = cfg.failsafe_clip_path;
        config_.failsafe_tone_enabled = cfg.failsafe_tone_enabled;
        config_.auto_resume_state = cfg.auto_resume_state;
        config_.auto_skip_on_fault = cfg.auto_skip_on_fault;
        config_.black_alarm_sec = cfg.black_alarm_sec;
        config_.black_autoskip_sec = cfg.black_autoskip_sec;
        config_.black_with_audio_autoskip_sec = cfg.black_with_audio_autoskip_sec;
        config_.freeze_alarm_sec = cfg.freeze_alarm_sec;
        config_.freeze_autoskip_sec = cfg.freeze_autoskip_sec;
        config_.freeze_with_audio_warn_sec = cfg.freeze_with_audio_warn_sec;
        config_.decode_stall_alarm_ms = cfg.decode_stall_alarm_ms;
        config_.decode_stall_autoskip_ms = cfg.decode_stall_autoskip_ms;
        config_.silence_alarm_sec = cfg.silence_alarm_sec;
        config_.clips_directory = cfg.clips_directory;
        config_.recordings_directory = cfg.recordings_directory;
    }
    if (clip_changed && failsafe_loop_active_.load(std::memory_order_relaxed)) {
        RequestFailsafeSlotUnload();
        RequestFailsafeSlotLoad();
    }
    BC_LOG_INFO("PlaylistEngine", "Runtime Engine config updated (failsafe_mode=" + cfg.failsafe_mode +
                                  ", failsafe_clip=" + cfg.failsafe_clip_path +
                                  ", black_alarm=" + std::to_string(cfg.black_alarm_sec) + "s)");
}

void PlaylistEngine::ResetHealthCounters() {
    underrun_frames_.store(0, std::memory_order_relaxed);
    gapless_switches_.store(0, std::memory_order_relaxed);
    audio_shortfall_frames_.store(0, std::memory_order_relaxed);
    audio_silence_frames_.store(0, std::memory_order_relaxed);
    audio_clip_frames_.store(0, std::memory_order_relaxed);
    auto_skip_count_.store(0, std::memory_order_relaxed);
    ResetWatchdogCounters();
    {
        std::lock_guard<std::mutex> tl(telemetry_mutex_);
        decode_ms_sum_ = 0.0;
        decode_ms_count_ = 0;
        max_decode_ms_ = 0.0;
    }
    BC_LOG_INFO("HealthMonitor", "Soak-test health counters reset to 0.");
}

bool PlaylistEngine::SaveState() const {
    if (config_.state_file.empty()) return false;
    try {
        std::filesystem::path p(config_.state_file);
        if (p.has_parent_path()) {
            std::error_code ec;
            std::filesystem::create_directories(p.parent_path(), ec);
        }

        JsonValue root = JsonValue::MakeObject();
        JsonValue arr = JsonValue::MakeArray();
        {
            std::lock_guard<std::mutex> lock(state_mutex_);
            root["active_index"] = active_index_;
            for (const auto& item : playlist_) {
                JsonValue o = JsonValue::MakeObject();
                o["id"] = item.id;
                o["type"] = (item.type == PlaylistItemType::LiveSdi) ? "live" : "clip";
                o["title"] = item.title;
                o["file_path"] = item.file_path;
                o["in_frame"] = item.in_frame;
                o["out_frame"] = item.out_frame;
                o["duration_frames"] = item.duration_frames;
                o["loop"] = item.loop;
                o["logo_file"] = item.logo_file;
                o["category"] = item.category;
                o["file_missing"] = item.file_missing;
                o["warning_text"] = item.warning_text;
                o["start_mode"] = item.start_mode;
                o["end_mode"] = item.end_mode;
                arr.PushBack(std::move(o));
            }
        }
        root["items"] = std::move(arr);

        std::filesystem::path tmp = p;
        tmp += ".tmp";
        {
            std::ofstream ofs(tmp, std::ios::out | std::ios::trunc);
            if (!ofs.is_open()) return false;
            ofs << root.Dump(true);
            ofs.flush();
        }
        std::error_code ec;
        std::filesystem::rename(tmp, p, ec);
        if (ec) {
            std::filesystem::copy_file(tmp, p, std::filesystem::copy_options::overwrite_existing, ec);
            std::filesystem::remove(tmp, ec);
        }
        return true;
    } catch (...) {
        return false;
    }
}

bool PlaylistEngine::LoadState() {
    if (config_.state_file.empty()) return false;
    std::ifstream ifs(config_.state_file);
    if (!ifs.is_open()) return false;

    std::ostringstream oss;
    oss << ifs.rdbuf();
    JsonValue root;
    if (!JsonValue::Parse(oss.str(), root)) return false;

    const auto* items = root.Find("items");
    if (!items || !items->IsArray()) return false;

    std::lock_guard<std::mutex> lock(state_mutex_);
    playlist_.clear();

    // First pass: find highest numeric ITEM-<N> across saved items so id_counter_ NEVER resets to 1 after restart!
    uint64_t max_id = 0;
    for (const auto& elem : items->AsArray()) {
        if (!elem.IsObject()) continue;
        std::string eid = elem.Find("id") ? elem.Find("id")->AsString() : "";
        if (eid.rfind("ITEM-", 0) == 0 && eid.size() > 5) {
            try {
                uint64_t parsed = std::stoull(eid.substr(5));
                if (parsed > max_id) max_id = parsed;
            } catch (...) {}
        }
    }
    if (max_id >= id_counter_.load(std::memory_order_relaxed)) {
        id_counter_.store(max_id + 1, std::memory_order_relaxed);
    }

    // Second pass: load items and auto-heal any pre-existing duplicate IDs
    std::unordered_set<std::string> seen_ids;
    int healed_dups = 0;
    for (const auto& elem : items->AsArray()) {
        if (!elem.IsObject()) continue;
        PlaylistItem it;
        it.id = elem.Find("id") ? elem.Find("id")->AsString() : GenerateItemId();
        if (it.id.empty() || !seen_ids.insert(it.id).second) {
            it.id = GenerateItemId();
            seen_ids.insert(it.id);
            healed_dups++;
        }
        std::string tp = elem.Find("type") ? elem.Find("type")->AsString("clip") : "clip";
        it.type = (tp == "live") ? PlaylistItemType::LiveSdi : PlaylistItemType::Clip;
        it.title = elem.Find("title") ? elem.Find("title")->AsString() : "";
        it.file_path = elem.Find("file_path") ? elem.Find("file_path")->AsString() : "";
        it.in_frame = elem.Find("in_frame") ? elem.Find("in_frame")->AsInt(0) : 0;
        it.out_frame = elem.Find("out_frame") ? elem.Find("out_frame")->AsInt(-1) : -1;
        it.duration_frames = elem.Find("duration_frames") ? elem.Find("duration_frames")->AsInt(0) : 0;
        it.loop = elem.Find("loop") ? elem.Find("loop")->AsBool(false) : false;
        it.logo_file = elem.Find("logo_file") ? elem.Find("logo_file")->AsString("") : "";
        it.category = elem.Find("category") ? elem.Find("category")->AsString("") : "";
        it.file_missing = elem.Find("file_missing") ? elem.Find("file_missing")->AsBool(false) : false;
        it.warning_text = elem.Find("warning_text") ? elem.Find("warning_text")->AsString("") : "";
        it.start_mode = elem.Find("start_mode") ? elem.Find("start_mode")->AsString("auto") : "auto";
        it.end_mode = elem.Find("end_mode") ? elem.Find("end_mode")->AsString(it.loop ? "loop" : "next") : (it.loop ? "loop" : "next");
        it.state = PlaylistItemState::Ready;
        playlist_.push_back(std::move(it));
    }
    if (!playlist_.empty()) {
        BC_LOG_INFO("PlaylistEngine", "Restored " + std::to_string(playlist_.size()) +
            " items from state file (next_id=ITEM-" + std::to_string(id_counter_.load(std::memory_order_relaxed)) +
            (healed_dups > 0 ? ", healed_duplicate_ids=" + std::to_string(healed_dups) : "") + ").");
    }
    return true;
}

} // namespace broadcast
