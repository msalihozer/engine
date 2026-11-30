#pragma once

#include "broadcast/media/mxf_probe.hpp"

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace broadcast {

// High-speed background media library indexer for large broadcast D:\Clips folders.
// Ensures clips.list RPC ALWAYS responds in < 5ms even with thousands of MXF files,
// while probing detailed codec/duration metadata asynchronously on a low-priority worker thread.
class MediaLibrary {
public:
    MediaLibrary() = default;
    ~MediaLibrary();

    void Start(const std::string& root_directory, bool mxf_only = true);
    void Stop();

    void TriggerRescan();
    std::vector<ClipMetadata> GetClipsSnapshot(bool mxf_only = true) const;
    bool IsIndexing() const { return indexing_.load(std::memory_order_acquire); }
    size_t TotalFiles() const;
    size_t ProbedFiles() const;

private:
    struct CachedEntry {
        ClipMetadata meta;
        int64_t mtime_ticks = 0;
        bool probed = false;
    };

    void WorkerLoop();
    void RefreshFileList();

    std::string root_dir_;
    bool mxf_only_ = true;

    std::atomic<bool> running_{false};
    std::atomic<bool> indexing_{false};
    std::atomic<bool> rescan_requested_{false};

    mutable std::mutex mutex_;
    std::condition_variable cv_;
    std::vector<std::string> ordered_keys_;
    std::unordered_map<std::string, CachedEntry> cache_;
    std::thread worker_;
};

} // namespace broadcast
