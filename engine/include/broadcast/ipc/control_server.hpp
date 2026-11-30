#pragma once

#include "broadcast/core/json.hpp"
#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/ipc/preview_shm.hpp"
#include "broadcast/media/media_library.hpp"
#include "broadcast/scheduler/playlist_engine.hpp"

#include <atomic>
#include <cstdint>
#include <string>
#include <thread>
#include <vector>

namespace broadcast {

class EngineRunner;

// Persistent TCP length-prefixed JSON-RPC control & telemetry server for BroadcastControlUI
// and future Master <-> Backup synchronization.
class ControlServer {
public:
    ControlServer(PlaylistEngine& engine, IVideoIOBackend& hardware,
                  MediaLibrary* media_library = nullptr,
                  PreviewShmPublisher* preview = nullptr,
                  EngineRunner* runner = nullptr);
    ~ControlServer();

    bool Start(const std::string& bind_address, int port);
    void Stop();

    bool IsRunning() const { return running_.load(std::memory_order_acquire); }

private:
    void AcceptLoop();
    void HandleClient(uintptr_t client_socket);
    JsonValue DispatchRequest(const std::string& method, const JsonValue& params, bool& ok, std::string& err);

    PlaylistEngine& engine_;
    IVideoIOBackend& hardware_;
    MediaLibrary* media_library_ = nullptr;
    PreviewShmPublisher* preview_ = nullptr;
    EngineRunner* runner_ = nullptr;

    std::string bind_address_;
    int port_ = 9550;
    std::atomic<bool> running_{false};
    uintptr_t listen_socket_ = ~static_cast<uintptr_t>(0);
    std::thread accept_thread_;
};

} // namespace broadcast
