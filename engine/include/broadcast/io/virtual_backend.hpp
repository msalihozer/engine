#pragma once

#include "broadcast/io/video_io_backend.hpp"

#include <atomic>
#include <mutex>
#include <thread>

namespace broadcast {

// High-precision virtual SDI hardware backend for development, CI, and hardware-free testing.
// Drives exact 25.000 fps (1080i50) via Windows High-Resolution Waitable Timer + QPC + MMCSS,
// and synthesizes a live animated EBU Bars + Timecode + 1kHz Audio virtual SDI Input stream.
class VirtualVideoIOBackend : public IVideoIOBackend {
public:
    VirtualVideoIOBackend() = default;
    ~VirtualVideoIOBackend() override;

    bool Initialize(const EngineConfig& config, std::shared_ptr<FramePool> pool, std::string* error_out = nullptr) override;
    bool Start(OutputPullCallback on_output_pull, InputPushCallback on_input_push, std::string* error_out = nullptr) override;
    void Stop() override;
    void Shutdown() override;

    bool SetBypassRelay(bool engage) override;
    HardwareStatus GetStatus() const override;

private:
    void ClockLoop();

    EngineConfig config_;
    std::shared_ptr<FramePool> pool_;
    OutputPullCallback output_cb_;
    InputPushCallback input_cb_;

    std::atomic<bool> initialized_{false};
    std::atomic<bool> running_{false};
    std::atomic<bool> bypass_engaged_{false};
    std::thread clock_thread_;

    mutable std::mutex status_mutex_;
    HardwareStatus status_;
};

} // namespace broadcast
