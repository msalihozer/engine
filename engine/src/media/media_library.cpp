#include "broadcast/media/media_library.hpp"
#include "broadcast/core/logger.hpp"

#include <algorithm>
#include <cctype>
#include <chrono>
#include <filesystem>
#include <unordered_set>

namespace broadcast {

namespace {

std::string PathToUtf8(const std::filesystem::path& p) {
    auto u8 = p.u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}

std::string ToLowerExt(const std::filesystem::path& p) {
    std::string ext = PathToUtf8(p.extension());
    std::transform(ext.begin(), ext.end(), ext.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return ext;
}

bool MatchesFilter(const std::filesystem::path& p, bool mxf_only) {
    std::string ext = ToLowerExt(p);
    if (mxf_only) return ext == ".mxf";
    return ext == ".mxf" || ext == ".mov" || ext == ".mp4" || ext == ".ts" || ext == ".mpg";
}

} // namespace

MediaLibrary::~MediaLibrary() {
    Stop();
}

void MediaLibrary::Start(const std::string& root_directory, bool mxf_only) {
    Stop();
    root_dir_ = root_directory;
    mxf_only_ = mxf_only;
    running_.store(true, std::memory_order_release);
    rescan_requested_.store(true, std::memory_order_release);

    // Do an instant filename/size scan synchronously (<10ms) so clips.list has data immediately
    RefreshFileList();

    worker_ = std::thread(&MediaLibrary::WorkerLoop, this);
    BC_LOG_INFO("MediaLibrary", "Background media indexer started for: " + root_dir_ +
                                " (discovered " + std::to_string(TotalFiles()) + " clips)");
}

void MediaLibrary::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel)) return;
    cv_.notify_all();
    if (worker_.joinable()) {
        worker_.join();
    }
}

void MediaLibrary::TriggerRescan() {
    rescan_requested_.store(true, std::memory_order_release);
    cv_.notify_one();
}

size_t MediaLibrary::TotalFiles() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return ordered_keys_.size();
}

size_t MediaLibrary::ProbedFiles() const {
    std::lock_guard<std::mutex> lock(mutex_);
    size_t n = 0;
    for (const auto& [k, v] : cache_) {
        if (v.probed) n++;
    }
    return n;
}

std::vector<ClipMetadata> MediaLibrary::GetClipsSnapshot(bool mxf_only) const {
    std::lock_guard<std::mutex> lock(mutex_);
    std::vector<ClipMetadata> out;
    out.reserve(ordered_keys_.size());
    for (const auto& k : ordered_keys_) {
        auto it = cache_.find(k);
        if (it == cache_.end()) continue;
        if (mxf_only) {
            std::filesystem::path p = std::filesystem::u8path(it->second.meta.file_path);
            if (ToLowerExt(p) != ".mxf") continue;
        }
        out.push_back(it->second.meta);
    }
    return out;
}

void MediaLibrary::RefreshFileList() {
    std::error_code ec;
    std::filesystem::path root = std::filesystem::u8path(root_dir_);
    if (!std::filesystem::exists(root, ec) || !std::filesystem::is_directory(root, ec)) {
        BC_LOG_WARN("MediaLibrary", "Clips directory not accessible: " + root_dir_);
        return;
    }

    struct DiskFile {
        std::string utf8_path;
        std::string display_name;
        uint64_t size_bytes = 0;
        int64_t mtime = 0;
    };

    std::vector<DiskFile> found;
    auto opts = std::filesystem::directory_options::skip_permission_denied;
    for (auto it = std::filesystem::recursive_directory_iterator(root, opts, ec);
         !ec && it != std::filesystem::recursive_directory_iterator();
         it.increment(ec)) {
        if (ec) {
            ec.clear();
            continue;
        }
        if (!it->is_regular_file(ec)) continue;
        const auto& p = it->path();
        if (!MatchesFilter(p, false)) continue;

        DiskFile df;
        df.utf8_path = PathToUtf8(p);
        auto rel = std::filesystem::relative(p, root, ec);
        df.display_name = ec ? PathToUtf8(p.filename()) : PathToUtf8(rel);
        df.size_bytes = it->file_size(ec);
        auto ftime = it->last_write_time(ec);
        df.mtime = ftime.time_since_epoch().count();
        found.push_back(std::move(df));
    }

    std::sort(found.begin(), found.end(), [](const DiskFile& a, const DiskFile& b) {
        return a.display_name < b.display_name;
    });

    std::lock_guard<std::mutex> lock(mutex_);
    std::unordered_set<std::string> seen;
    ordered_keys_.clear();
    ordered_keys_.reserve(found.size());

    for (const auto& df : found) {
        seen.insert(df.utf8_path);
        ordered_keys_.push_back(df.utf8_path);

        auto it = cache_.find(df.utf8_path);
        if (it == cache_.end() || it->second.mtime_ticks != df.mtime || it->second.meta.file_size_bytes != df.size_bytes) {
            CachedEntry entry;
            entry.mtime_ticks = df.mtime;
            entry.probed = false;
            entry.meta.file_path = df.utf8_path;
            entry.meta.file_name = df.display_name;
            entry.meta.file_size_bytes = df.size_bytes;
            entry.meta.video_codec = "taranıyor...";
            entry.meta.valid = true;
            cache_[df.utf8_path] = std::move(entry);
        }
    }

    // Prune removed files
    for (auto it = cache_.begin(); it != cache_.end(); ) {
        if (seen.find(it->first) == seen.end()) {
            it = cache_.erase(it);
        } else {
            ++it;
        }
    }
}

void MediaLibrary::WorkerLoop() {
    while (running_.load(std::memory_order_acquire)) {
        if (rescan_requested_.exchange(false, std::memory_order_acq_rel)) {
            RefreshFileList();
        }

        // Find next unprobed clip
        std::string next_path;
        std::string display_name;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            for (const auto& key : ordered_keys_) {
                auto it = cache_.find(key);
                if (it != cache_.end() && !it->second.probed) {
                    next_path = key;
                    display_name = it->second.meta.file_name;
                    break;
                }
            }
        }

        if (!next_path.empty()) {
            indexing_.store(true, std::memory_order_release);
            ClipMetadata probed = MxfProbe::ProbeFile(next_path);
            probed.file_name = display_name;
            {
                std::lock_guard<std::mutex> lock(mutex_);
                auto it = cache_.find(next_path);
                if (it != cache_.end()) {
                    it->second.meta = std::move(probed);
                    it->second.probed = true;
                }
            }
            // Brief yield so background probing never competes with real-time AJA Playout I/O
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        } else {
            indexing_.store(false, std::memory_order_release);
            std::unique_lock<std::mutex> lock(mutex_);
            cv_.wait_for(lock, std::chrono::seconds(15), [this] {
                return !running_.load(std::memory_order_acquire) || rescan_requested_.load(std::memory_order_acquire);
            });
            if (running_.load(std::memory_order_acquire)) {
                rescan_requested_.store(true, std::memory_order_release);
            }
        }
    }
}

} // namespace broadcast
