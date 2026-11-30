#include "broadcast/service/engine_runner.hpp"
#include "broadcast/core/logger.hpp"

extern "C" {
#include <libavutil/log.h>
}

namespace broadcast {

EngineRunner::~EngineRunner() {
    Stop();
}

bool EngineRunner::Start(const std::string& config_path, bool console_logging) {
    av_log_set_level(AV_LOG_ERROR);
    std::string cfg_err;
    config_ = EngineConfig::LoadFromFile(config_path, &cfg_err);

    Logger::Instance().Initialize(
        config_.log_directory,
        Logger::LevelFromString(config_.log_level),
        console_logging);

    BC_LOG_INFO("EngineRunner", "============================================================");
    BC_LOG_INFO("EngineRunner", "Broadcast TV Playout & Ingest Engine starting...");
    BC_LOG_INFO("EngineRunner", "Node=" + config_.node_id + " Role=" + config_.role +
                                " Standard=" + config_.format.StandardName() +
                                " Backend=" + config_.backend);
    if (!cfg_err.empty()) {
        BC_LOG_WARN("EngineRunner", "Config fallback warning: " + cfg_err);
    }

    playlist_engine_ = std::make_unique<PlaylistEngine>(config_);
    if (!playlist_engine_->Initialize()) {
        BC_LOG_FATAL("EngineRunner", "PlaylistEngine initialization failed.");
        return false;
    }

    preview_shm_ = std::make_unique<PreviewShmPublisher>();
    if (preview_shm_->Start(config_.preview_shared_memory,
                            config_.format.width, config_.format.height,
                            config_.preview_width, config_.preview_height)) {
        playlist_engine_->SetPreviewCallback(
            [this](const MediaFramePtr& prog, const MediaFramePtr& sdi) {
                if (preview_shm_) preview_shm_->SubmitFrames(prog, sdi);
            });
    }

    hardware_ = CreateVideoIOBackend(config_.backend);
    std::string hw_err;
    if (!hardware_->Initialize(config_, playlist_engine_->Pool(), &hw_err)) {
        BC_LOG_WARN("EngineRunner", "Requested backend '" + config_.backend + "' failed (" + hw_err +
                                    "); falling back to VirtualSDI for safe startup.");
        hardware_ = CreateVideoIOBackend("virtual");
        hardware_->Initialize(config_, playlist_engine_->Pool(), &hw_err);
    }

    if (!hardware_->Start(
            [this](int64_t seq) { return playlist_engine_->PullProgramFrame(seq); },
            [this](MediaFramePtr f) { playlist_engine_->PushCapturedFrame(std::move(f)); },
            &hw_err)) {
        BC_LOG_FATAL("EngineRunner", "Failed to start hardware I/O clock: " + hw_err);
        Stop();
        return false;
    }

    media_library_ = std::make_unique<MediaLibrary>();
    media_library_->Start(config_.clips_directory, true);

    control_server_ = std::make_unique<ControlServer>(*playlist_engine_, *hardware_, media_library_.get(), preview_shm_.get());
    if (!control_server_->Start(config_.ipc_bind_address, config_.ipc_port)) {
        BC_LOG_FATAL("EngineRunner", "Failed to start IPC control server.");
        Stop();
        return false;
    }

    running_.store(true, std::memory_order_release);
    BC_LOG_INFO("EngineRunner", "Broadcast Engine READY & ON-LINE.");
    return true;
}

void EngineRunner::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel) && !playlist_engine_) {
        return;
    }

    BC_LOG_INFO("EngineRunner", "Shutting down Broadcast Engine safely...");
    if (control_server_) {
        control_server_->Stop();
        control_server_.reset();
    }
    if (media_library_) {
        media_library_->Stop();
        media_library_.reset();
    }
    if (hardware_) {
        hardware_->Stop();
        hardware_->Shutdown();
        hardware_.reset();
    }
    if (playlist_engine_) {
        playlist_engine_->SetPreviewCallback(nullptr);
        playlist_engine_->Shutdown();
        playlist_engine_.reset();
    }
    if (preview_shm_) {
        preview_shm_->Stop();
        preview_shm_.reset();
    }
    BC_LOG_INFO("EngineRunner", "Shutdown complete.");
    Logger::Instance().Shutdown();
}

} // namespace broadcast
