#pragma once

#include "broadcast/core/config.hpp"
#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/ipc/control_server.hpp"
#include "broadcast/ipc/preview_shm.hpp"
#include "broadcast/media/media_library.hpp"
#include "broadcast/scheduler/playlist_engine.hpp"

#include <atomic>
#include <memory>
#include <string>

namespace broadcast {

// Top-level orchestrator owning the Engine, Hardware I/O, Preview SHM, and Control Server.
// Used identically in Windows Service mode and interactive Console mode.
class EngineRunner {
public:
    EngineRunner() = default;
    ~EngineRunner();

    bool Start(const std::string& config_path, bool console_logging);
    void Stop();
    bool IsRunning() const { return running_.load(std::memory_order_acquire); }

private:
    EngineConfig config_;
    std::unique_ptr<PlaylistEngine> playlist_engine_;
    std::unique_ptr<MediaLibrary> media_library_;
    std::unique_ptr<IVideoIOBackend> hardware_;
    std::unique_ptr<PreviewShmPublisher> preview_shm_;
    std::unique_ptr<ControlServer> control_server_;
    std::atomic<bool> running_{false};
};

} // namespace broadcast
