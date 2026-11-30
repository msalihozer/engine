#pragma once

#include <atomic>
#include <cstddef>
#include <vector>

namespace broadcast {

// Wait-free Single-Producer Single-Consumer ring buffer for real-time audio/video frame handoff.
// Uses power-of-two capacity and cache-line separated atomics to avoid false sharing.
template <typename T>
class SpscRingBuffer {
public:
    explicit SpscRingBuffer(size_t requested_capacity) {
        size_t cap = 2;
        while (cap < requested_capacity + 1) {
            cap <<= 1;
        }
        mask_ = cap - 1;
        buffer_.resize(cap);
    }

    bool TryPush(T item) {
        const size_t head = head_.load(std::memory_order_relaxed);
        const size_t next = (head + 1) & mask_;
        if (next == tail_.load(std::memory_order_acquire)) {
            return false; // full
        }
        buffer_[head] = std::move(item);
        head_.store(next, std::memory_order_release);
        return true;
    }

    bool TryPop(T& out) {
        const size_t tail = tail_.load(std::memory_order_relaxed);
        if (tail == head_.load(std::memory_order_acquire)) {
            return false; // empty
        }
        out = std::move(buffer_[tail]);
        buffer_[tail] = T{};
        tail_.store((tail + 1) & mask_, std::memory_order_release);
        return true;
    }

    void Clear() {
        T tmp;
        while (TryPop(tmp)) {}
    }

    size_t Size() const {
        const size_t head = head_.load(std::memory_order_acquire);
        const size_t tail = tail_.load(std::memory_order_acquire);
        return (head - tail) & mask_;
    }

    size_t Capacity() const {
        return mask_;
    }

    bool Empty() const {
        return Size() == 0;
    }

private:
    std::vector<T> buffer_;
    size_t mask_ = 0;
    alignas(64) std::atomic<size_t> head_{0};
    alignas(64) std::atomic<size_t> tail_{0};
};

} // namespace broadcast
