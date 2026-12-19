#pragma once

#include "broadcast/core/config.hpp"
#include "broadcast/core/system_metrics.hpp"
#include "broadcast/graphics/overlay_compositor.hpp"
#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/ipc/control_server.hpp"
#include "broadcast/ipc/preview_shm.hpp"
#include "broadcast/media/media_library.hpp"
#include "broadcast/scheduler/playlist_engine.hpp"

#include <atomic>
#include <memory>
#include <mutex>
#include <string>
#include <thread>

namespace broadcast {

// Top-level orchestrator owning the Engine, Hardware I/O, Preview SHM, Health Auditor, and Control Server.
class EngineRunner {
public:
    EngineRunner() = default;
    ~EngineRunner();

    bool Start(const std::string& config_path, bool console_logging);
    void Stop();
    bool IsRunning() const { return running_.load(std::memory_order_acquire); }

    // Live Hardware I/O Hot-Reconfiguration & Telemetry APIs (used by ControlServer)
    HardwareStatus GetHardwareStatus() const;
    bool SetBypassRelay(bool engage);
    SystemResourceSnapshot GetSystemMetrics() const;
    std::string GetTelemetryCsvPath() const;
    EngineConfig GetActiveConfig() const;
    std::string GetConfigPath() const;
    bool UpdateEngineConfig(const EngineConfig& updated_cfg, bool* restart_required_out = nullptr, std::string* error_out = nullptr);
    bool ApplyHardwareConfig(const EngineConfig& updated_cfg, std::string* error_out = nullptr);
    void ResetHealthCounters();
    OverlayCompositor* GetCompositor() { return compositor_.get(); }
    bool PersistGraphicsConfig(const GraphicsConfig& gcfg, std::string* error_out = nullptr);

private:
    void HealthAuditLoop();

    std::string config_path_;
    mutable std::mutex config_mutex_;
    EngineConfig config_;

    std::unique_ptr<PlaylistEngine> playlist_engine_;
    std::unique_ptr<OverlayCompositor> compositor_;
    std::unique_ptr<MediaLibrary> media_library_;

    mutable std::mutex hw_mutex_;
    std::unique_ptr<IVideoIOBackend> hardware_;

    std::unique_ptr<PreviewShmPublisher> preview_shm_;
    std::unique_ptr<ControlServer> control_server_;

    SystemMetricsMonitor sys_metrics_monitor_;
    mutable std::mutex sys_metrics_mutex_;
    SystemResourceSnapshot last_sys_metrics_;
    std::string telemetry_csv_path_;
    std::thread health_thread_;

    std::atomic<bool> running_{false};
};

} // namespace broadcast
