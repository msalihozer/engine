#pragma once

#include "broadcast/io/video_io_backend.hpp"

#include <atomic>
#include <mutex>
#include <thread>

namespace broadcast {

// Production AJA NTV2 SDK (libajantv2) SDI I/O Backend for Kona / Corvid / Io cards.
// Supports simultaneous SDI Playout (AutoCirculate Output) + SDI Capture (AutoCirculate Input),
// External Genlock Reference, RP188 Timecode, 8/16ch 48kHz PCM Audio, and Hardware Bypass Relay.
class AjaNtv2Backend : public IVideoIOBackend {
public:
    AjaNtv2Backend();
    ~AjaNtv2Backend() override;

    bool Initialize(const EngineConfig& config, std::shared_ptr<FramePool> pool, std::string* error_out = nullptr) override;
    bool Start(OutputPullCallback on_output_pull, InputPushCallback on_input_push, std::string* error_out = nullptr) override;
    void Stop() override;
    void Shutdown() override;

    bool SetBypassRelay(bool engage) override;
    HardwareStatus GetStatus() const override;

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;

    EngineConfig config_;
    std::shared_ptr<FramePool> pool_;
    OutputPullCallback output_cb_;
    InputPushCallback input_cb_;

    std::atomic<bool> initialized_{false};
    std::atomic<bool> running_{false};
    std::thread playout_thread_;
    std::thread capture_thread_;

    mutable std::mutex status_mutex_;
    HardwareStatus status_;

    void PlayoutLoop();
    void CaptureLoop();
    void SharedLiveReaderLoop();
};

} // namespace broadcast
