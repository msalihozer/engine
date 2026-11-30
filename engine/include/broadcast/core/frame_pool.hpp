#pragma once

#include "broadcast/core/types.hpp"

#include <atomic>
#include <mutex>
#include <vector>

namespace broadcast {

// Fixed-capacity pre-allocated pool of MediaFrames.
// Returning a shared_ptr releases the frame back into the pool without calling delete/new.
class FramePool : public std::enable_shared_from_this<FramePool> {
public:
    static std::shared_ptr<FramePool> Create(const VideoFormatSpec& spec, size_t capacity) {
        auto pool = std::shared_ptr<FramePool>(new FramePool(spec, capacity));
        return pool;
    }

    MediaFramePtr Acquire() {
        MediaFrame* raw = nullptr;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            if (!free_list_.empty()) {
                raw = free_list_.back();
                free_list_.pop_back();
            }
        }
        if (!raw) {
            // Emergency fallback if pool temporarily exhausted (tracked as metric)
            overflow_allocs_.fetch_add(1, std::memory_order_relaxed);
            auto fallback = std::make_shared<MediaFrame>();
            fallback->AllocateFor(spec_);
            return fallback;
        }

        in_use_.fetch_add(1, std::memory_order_relaxed);
        raw->audio_samples = spec_.samples_per_frame;
        raw->audio_peak_dbfs.fill(-96.0f);
        raw->source_label.clear();

        auto self = shared_from_this();
        return MediaFramePtr(raw, [self](MediaFrame* f) {
            self->Release(f);
        });
    }

    size_t Capacity() const { return storage_.size(); }
    size_t InUse() const { return in_use_.load(std::memory_order_relaxed); }
    uint64_t OverflowAllocations() const { return overflow_allocs_.load(std::memory_order_relaxed); }
    const VideoFormatSpec& Format() const { return spec_; }

private:
    FramePool(const VideoFormatSpec& spec, size_t capacity)
        : spec_(spec), storage_(capacity) {
        free_list_.reserve(capacity);
        for (size_t i = 0; i < capacity; ++i) {
            storage_[i].AllocateFor(spec);
            free_list_.push_back(&storage_[i]);
        }
    }

    void Release(MediaFrame* f) {
        in_use_.fetch_sub(1, std::memory_order_relaxed);
        std::lock_guard<std::mutex> lock(mutex_);
        free_list_.push_back(f);
    }

    VideoFormatSpec spec_;
    std::vector<MediaFrame> storage_;
    std::vector<MediaFrame*> free_list_;
    std::mutex mutex_;
    std::atomic<size_t> in_use_{0};
    std::atomic<uint64_t> overflow_allocs_{0};
};

} // namespace broadcast
