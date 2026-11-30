#pragma once

#include "broadcast/io/video_io_backend.hpp"

#include <atomic>
#include <mutex>

namespace broadcast {

// Production Blackmagic Design DeckLink SDK (COM) SDI I/O Backend.
// Supports simultaneous IDeckLinkOutput (Playout) + IDeckLinkInput (Live Pass-through / Ingest),
// 1080i50 UYVY/v210, 48kHz 32-bit PCM embedded audio, Genlock Reference status, and RP188 Timecode.
class DeckLinkBackend : public IVideoIOBackend {
public:
    DeckLinkBackend();
    ~DeckLinkBackend() override;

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

    mutable std::mutex status_mutex_;
    HardwareStatus status_;
};

} // namespace broadcast
