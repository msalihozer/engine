#pragma once

#include "broadcast/core/json.hpp"
#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/ipc/preview_shm.hpp"
#include "broadcast/media/media_library.hpp"
#include "broadcast/scheduler/playlist_engine.hpp"

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace broadcast {

class EngineRunner;

struct ClientSession {
    uint64_t id = 0;
    uintptr_t socket = ~static_cast<uintptr_t>(0);
    std::string remote_ip;
    uint16_t remote_port = 0;
    std::string connected_at;
    std::string last_method;
    std::string client_name;
    uint64_t command_count = 0;
    bool is_audio_stream = false;
};

// Persistent TCP length-prefixed JSON-RPC control & telemetry server for BroadcastControlUI,
// BroadcastEngineManager, and Master <-> Backup synchronization.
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
    void HandleClient(uintptr_t client_socket, uint64_t session_id);
    JsonValue DispatchRequest(const std::string& method, const JsonValue& params,
                              uint64_t session_id, bool& ok, std::string& err);
    static bool IsAllowedWhileLocked(const std::string& method);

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

    mutable std::mutex sessions_mu_;
    std::unordered_map<uint64_t, ClientSession> sessions_;
    std::atomic<uint64_t> next_session_id_{1};
    std::atomic<bool> control_locked_{false};
};

} // namespace broadcast
