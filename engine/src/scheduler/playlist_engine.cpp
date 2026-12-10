#include "broadcast/scheduler/playlist_engine.hpp"
#include "broadcast/core/json.hpp"
#include "broadcast/core/logger.hpp"
#include "broadcast/scheduler/failsafe_generator.hpp"

#include <algorithm>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <sstream>

namespace broadcast {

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
            if (local_item.loop && !stop_flag_.load(std::memory_order_acquire)) {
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
    size_t capture_cap = capture_ring_.Capacity();
    // 2 decoder rings + capture ring + ingest writer queue + hold/preview headroom
    size_t pool_size = playout_cap * 2 + capture_cap + 64;
    pool_ = FramePool::Create(config_.format, pool_size);

    slots_[0] = std::make_unique<DecoderSlot>(pool_, config_.format, static_cast<size_t>(std::max(8, config_.playout_ring_frames)));
    slots_[1] = std::make_unique<DecoderSlot>(pool_, config_.format, static_cast<size_t>(std::max(8, config_.playout_ring_frames)));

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

void PlaylistEngine::PrerollWorkerLoop() {
    while (true) {
        PlaylistItem target;
        int slot_idx = 1;
        {
            std::unique_lock<std::mutex> lock(preroll_mutex_);
            preroll_cv_.wait(lock, [this] { return preroll_stop_ || preroll_pending_; });
            if (preroll_stop_) break;
            target = preroll_target_item_;
            slot_idx = preroll_target_slot_;
            preroll_pending_ = false;
        }

        if (target.type == PlaylistItemType::Clip) {
            std::string err;
            BC_LOG_INFO("PlaylistEngine", "Pre-rolling next clip into standby slot: " + target.title);
            if (!slots_[slot_idx]->Load(target, &err)) {
                BC_LOG_ERROR("PlaylistEngine", "Pre-roll failed for " + target.title + ": " + err);
                std::lock_guard<std::mutex> sl(state_mutex_);
                int idx = FindItemIndexLocked(target.id);
                if (idx >= 0) {
                    playlist_[idx].state = PlaylistItemState::Error;
                    playlist_[idx].error_message = err;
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
    // Resolve relative filename inside clips_directory if not an absolute path
    std::string resolved_path = file_path;
    if (!resolved_path.empty()) {
        std::filesystem::path fp(resolved_path);
        if (!fp.is_absolute() && !config_.clips_directory.empty()) {
            resolved_path = (std::filesystem::path(config_.clips_directory) / fp).string();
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
        item.title = !title_override.empty() ? title_override : std::filesystem::path(resolved_path).filename().string();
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

bool PlaylistEngine::UpdateItem(const std::string& item_id, const std::string* title,
                                const std::string* logo_file, const std::string* category,
                                const int64_t* in_frame, const int64_t* out_frame,
                                const bool* loop, std::string* error_out) {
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
        if (loop) it.loop = *loop;
        if (in_frame) it.in_frame = std::max<int64_t>(0, *in_frame);
        if (out_frame) it.out_frame = *out_frame;
        if (it.out_frame > it.in_frame) {
            it.duration_frames = it.out_frame - it.in_frame;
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

    for (auto& it : snapshot) {
        if (it.type != PlaylistItemType::Clip) continue;
        std::error_code ec;
        bool exists = !it.file_path.empty() && std::filesystem::exists(it.file_path, ec);
        bool now_missing = !exists;
        std::string warn;
        std::string err_msg;
        int64_t probed_dur = it.duration_frames;
        int64_t probed_out = it.out_frame;

        if (!exists) {
            missing_count++;
            err_msg = "Dosya diskte yok: " + it.file_path;
        } else if (it.file_missing || it.duration_frames <= 0) {
            ClipMetadata meta = MxfProbe::ProbeFile(it.file_path);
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
        int idx = FindItemIndexLocked(it.id);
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

bool PlaylistEngine::Play(std::string* error_out) {
    PlaylistItem to_load;
    bool need_load = false;

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (transport_state_ == TransportState::Paused) {
            transport_state_ = TransportState::Playing;
            paused_hold_frame_.reset();
            BC_LOG_INFO("PlaylistEngine", "Resumed playback from pause.");
            return true;
        }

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
        active_clip_played_frames_ = 0;
        active_live_elapsed_frames_ = 0;
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            playlist_[active_index_].state = PlaylistItemState::OnAir;
        }
        TriggerPrerollNextLocked();
    }

    SaveState();
    ApplyItemLogoIfConfigured(to_load);
    BC_LOG_INFO("PlaylistEngine", "ON AIR: " + to_load.title);
    return true;
}

void PlaylistEngine::Pause() {
    std::lock_guard<std::mutex> lock(state_mutex_);
    if (transport_state_ == TransportState::Playing) {
        transport_state_ = TransportState::Paused;
        BC_LOG_INFO("PlaylistEngine", "Transport PAUSED (frame hold).");
    }
}

void PlaylistEngine::Stop() {
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        transport_state_ = TransportState::Stopped;
        paused_hold_frame_.reset();
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            playlist_[active_index_].state = PlaylistItemState::Ready;
        }
        active_clip_played_frames_ = 0;
        active_live_elapsed_frames_ = 0;
        cued_index_ = -1;
    }
    slots_[0]->Unload();
    slots_[1]->Unload();
    BC_LOG_INFO("PlaylistEngine", "Transport STOPPED.");
}

void PlaylistEngine::AdvanceToNextOnAir() {
    PlaylistItem on_air_copy;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            playlist_[active_index_].state = PlaylistItemState::Done;
            BC_LOG_INFO("ClipAudit",
                        "FINISHED clip=" + playlist_[active_index_].title +
                        " played_frames=" + std::to_string(active_clip_played_frames_) +
                        " underruns=" + std::to_string(underrun_frames_.load(std::memory_order_relaxed)) +
                        " audio_shortfalls=" + std::to_string(audio_shortfall_frames_.load(std::memory_order_relaxed)) +
                        " silence_frames=" + std::to_string(audio_silence_frames_.load(std::memory_order_relaxed)));
        }

        int next_idx = (cued_index_ >= 0 && cued_index_ < static_cast<int>(playlist_.size()))
                           ? cued_index_
                           : FindNextRunnableIndexLocked(active_index_);

        if (next_idx < 0) {
            BC_LOG_INFO("PlaylistEngine", "End of rundown reached; switching to failsafe/black.");
            transport_state_ = TransportState::Stopped;
            active_index_ = -1;
            cued_index_ = -1;
            return;
        }

        active_index_ = next_idx;
        cued_index_ = -1;
        active_clip_played_frames_ = 0;
        active_live_elapsed_frames_ = 0;
        playlist_[active_index_].state = PlaylistItemState::OnAir;
        on_air_copy = playlist_[active_index_];

        if (playlist_[active_index_].type == PlaylistItemType::Clip) {
            // Atomic O(1) swap of active and standby decoder slots -> ZERO dropped frames!
            std::swap(active_slot_idx_, standby_slot_idx_);
            gapless_switches_.fetch_add(1, std::memory_order_relaxed);
        }

        BC_LOG_INFO("PlaylistEngine", "GAPLESS SWITCH -> ON AIR: " + playlist_[active_index_].title);
        TriggerPrerollNextLocked();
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
        playlist_[active_index_].state = PlaylistItemState::OnAir;
        playlist_[active_index_].file_missing = false;
        playlist_[active_index_].error_message.clear();
        if (target.type == PlaylistItemType::Clip) {
            std::swap(active_slot_idx_, standby_slot_idx_);
            gapless_switches_.fetch_add(1, std::memory_order_relaxed);
        }
        TriggerPrerollNextLocked();
    }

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
    std::lock_guard<std::mutex> lock(state_mutex_);
    emergency_slate_ = enabled;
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

MediaFramePtr PlaylistEngine::MakeFailsafeFrame(int64_t output_seq, const std::string& reason) {
    auto f = pool_->Acquire();
    f->timecode = Timecode::FromFrameCount(output_seq, config_.format.fps_num / std::max(1, config_.format.fps_den));
    f->frame_index = output_seq;

    if (config_.failsafe_mode == "black") {
        FailsafeGenerator::FillBlack(*f);
    } else if (config_.failsafe_mode == "slate") {
        FailsafeGenerator::FillSlate(*f, "BROADCAST ENGINE - STANDBY", reason + "  TC " + f->timecode.ToString(), output_seq);
    } else {
        FailsafeGenerator::FillEbuColorBars(*f, config_.failsafe_tone_enabled, output_seq, reason + " " + f->timecode.ToString());
    }
    f->source_label = reason;
    return f;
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
    TransportState tstate = TransportState::Stopped;
    bool current_is_live_item = false;
    int64_t current_live_dur = 0;

    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        is_emergency = emergency_slate_;
        is_live_override = live_override_;
        tstate = transport_state_;
        if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
            current_is_live_item = (playlist_[active_index_].type == PlaylistItemType::LiveSdi);
            current_live_dur = playlist_[active_index_].duration_frames;
        }
    }

    if (is_emergency) {
        out_frame = MakeFailsafeFrame(output_seq, "EMERGENCY SLATE");
    } else if (is_live_override || (tstate == TransportState::Playing && current_is_live_item)) {
        MediaFramePtr cap;
        if (!capture_ring_.TryPop(cap)) {
            std::lock_guard<std::mutex> cl(latest_capture_mutex_);
            cap = latest_capture_frame_;
        }
        if (cap) {
            out_frame = cap;
            out_frame->source = FrameSource::LiveSdi;
        } else {
            out_frame = MakeFailsafeFrame(output_seq, "NO SDI INPUT SIGNAL");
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
        out_frame = MakeHoldOrBlackFrame(output_seq, hold, "PAUSED");
    } else if (tstate == TransportState::Playing) {
        DecoderSlot* active = slots_[active_slot_idx_].get();
        if (active->TryPopFrame(out_frame)) {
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
            // Exact frame boundary reached -> switch atomically to standby slot!
            AdvanceToNextOnAir();
            bool still_playing = false;
            bool next_is_live = false;
            MediaFramePtr hold;
            {
                std::lock_guard<std::mutex> lock(state_mutex_);
                still_playing = (transport_state_ == TransportState::Playing);
                if (active_index_ >= 0 && active_index_ < static_cast<int>(playlist_.size())) {
                    next_is_live = (playlist_[active_index_].type == PlaylistItemType::LiveSdi);
                }
                hold = paused_hold_frame_;
            }
            if (!still_playing) {
                out_frame = MakeFailsafeFrame(output_seq, "RUNDOWN STANDBY");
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
                } else {
                    // Next clip is still buffering frame 0 -> hold last clean frame (NEVER flash color bars!)
                    out_frame = MakeHoldOrBlackFrame(output_seq, hold, "CLIP TRANSITION HOLD");
                }
            }
        } else {
            // Brief decode stall / underrun protection: never freeze hardware DMA and NEVER flash color bars!
            uint64_t ucount = underrun_frames_.fetch_add(1, std::memory_order_relaxed) + 1;
            if (ucount <= 10 || (ucount % 25) == 0) {
                BC_LOG_WARN("VideoHealth", "PLAYOUT_UNDERRUN total=" + std::to_string(ucount) +
                                           " buf=" + std::to_string(active->BufferDepth()) + "/" +
                                           std::to_string(active->BufferCapacity()));
            }
            MediaFramePtr hold;
            {
                std::lock_guard<std::mutex> lock(state_mutex_);
                hold = paused_hold_frame_;
            }
            out_frame = MakeHoldOrBlackFrame(output_seq, hold, "BUFFER UNDERRUN HOLD");
        }
    } else {
        out_frame = MakeFailsafeFrame(output_seq, "STANDBY");
    }

    total_program_frames_.fetch_add(1, std::memory_order_relaxed);

    // Real-time audio & decode health auditing (zero allocations)
    if (out_frame->source == FrameSource::FileClip) {
        if (out_frame->audio_shortfall) {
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
        if (max_db >= -0.5f) {
            audio_clip_frames_.fetch_add(1, std::memory_order_relaxed);
        }
        if (max_db < -72.0f) {
            audio_silence_frames_.fetch_add(1, std::memory_order_relaxed);
            consecutive_silent_frames_++;
            if (consecutive_silent_frames_ == 50 && !silence_alarm_active_) {
                silence_alarm_active_ = true;
                BC_LOG_WARN("AudioHealth", "AUDIO_SILENCE_DETECTED (>2.0s below -72 dBFS) clip=" +
                                           out_frame->source_label + " tc=" + out_frame->timecode.ToString());
            }
        } else {
            if (silence_alarm_active_) {
                silence_alarm_active_ = false;
                BC_LOG_INFO("AudioHealth", "AUDIO_SILENCE_CLEARED peak=" + std::to_string(static_cast<int>(max_db)) + " dBFS");
            }
            consecutive_silent_frames_ = 0;
        }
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
    return t;
}

void PlaylistEngine::ResetHealthCounters() {
    underrun_frames_.store(0, std::memory_order_relaxed);
    gapless_switches_.store(0, std::memory_order_relaxed);
    audio_shortfall_frames_.store(0, std::memory_order_relaxed);
    audio_silence_frames_.store(0, std::memory_order_relaxed);
    audio_clip_frames_.store(0, std::memory_order_relaxed);
    consecutive_silent_frames_ = 0;
    silence_alarm_active_ = false;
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
    for (const auto& elem : items->AsArray()) {
        if (!elem.IsObject()) continue;
        PlaylistItem it;
        it.id = elem.Find("id") ? elem.Find("id")->AsString() : GenerateItemId();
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
        it.state = PlaylistItemState::Ready;
        playlist_.push_back(std::move(it));
    }
    if (!playlist_.empty()) {
        BC_LOG_INFO("PlaylistEngine", "Restored " + std::to_string(playlist_.size()) + " items from state file.");
    }
    return true;
}

} // namespace broadcast
