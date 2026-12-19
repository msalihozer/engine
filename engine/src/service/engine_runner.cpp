#include "broadcast/service/engine_runner.hpp"
#include "broadcast/core/logger.hpp"

extern "C" {
#include <libavutil/log.h>
}

#include <chrono>
#include <cstdio>
#include <ctime>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <sstream>

namespace broadcast {

EngineRunner::~EngineRunner() {
    Stop();
}

bool EngineRunner::Start(const std::string& config_path, bool console_logging) {
    av_log_set_level(AV_LOG_ERROR);
    config_path_ = config_path;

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

    compositor_ = std::make_unique<OverlayCompositor>();
    compositor_->Initialize(config_.format, config_.graphics);
    playlist_engine_->SetOverlayCompositor(compositor_.get());

    preview_shm_ = std::make_unique<PreviewShmPublisher>();
    if (preview_shm_->Start(config_.preview_shared_memory,
                            config_.format.width, config_.format.height,
                            config_.preview_width, config_.preview_height)) {
        playlist_engine_->SetPreviewCallback(
            [this](const MediaFramePtr& prog, const MediaFramePtr& sdi) {
                if (preview_shm_) preview_shm_->SubmitFrames(prog, sdi);
            });
    }

    {
        std::lock_guard<std::mutex> hl(hw_mutex_);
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
    }

    media_library_ = std::make_unique<MediaLibrary>();
    media_library_->Start(config_.clips_directory, true);

    running_.store(true, std::memory_order_release);
    health_thread_ = std::thread(&EngineRunner::HealthAuditLoop, this);

    control_server_ = std::make_unique<ControlServer>(
        *playlist_engine_,
        *hardware_,
        media_library_.get(),
        preview_shm_.get(),
        this);
    if (!control_server_->Start(config_.ipc_bind_address, config_.ipc_port)) {
        BC_LOG_FATAL("EngineRunner", "Failed to start IPC control server.");
        Stop();
        return false;
    }

    BC_LOG_INFO("EngineRunner", "Broadcast Engine READY & ON-LINE.");
    return true;
}

void EngineRunner::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel) && !playlist_engine_) {
        return;
    }

    BC_LOG_INFO("EngineRunner", "Shutting down Broadcast Engine safely...");
    if (health_thread_.joinable()) {
        health_thread_.join();
    }
    if (control_server_) {
        control_server_->Stop();
        control_server_.reset();
    }
    if (media_library_) {
        media_library_->Stop();
        media_library_.reset();
    }
    {
        std::lock_guard<std::mutex> hl(hw_mutex_);
        if (hardware_) {
            hardware_->Stop();
            hardware_->Shutdown();
            hardware_.reset();
        }
    }
    if (playlist_engine_) {
        playlist_engine_->SetOverlayCompositor(nullptr);
        playlist_engine_->SetPreviewCallback(nullptr);
        playlist_engine_->Shutdown();
        playlist_engine_.reset();
    }
    if (compositor_) {
        compositor_->Shutdown();
        compositor_.reset();
    }
    if (preview_shm_) {
        preview_shm_->Stop();
        preview_shm_.reset();
    }
    BC_LOG_INFO("EngineRunner", "Shutdown complete.");
    Logger::Instance().Shutdown();
}

HardwareStatus EngineRunner::GetHardwareStatus() const {
    std::lock_guard<std::mutex> hl(hw_mutex_);
    if (!hardware_) return HardwareStatus{};
    return hardware_->GetStatus();
}

bool EngineRunner::SetBypassRelay(bool engage) {
    std::lock_guard<std::mutex> hl(hw_mutex_);
    if (!hardware_) return false;
    return hardware_->SetBypassRelay(engage);
}

bool EngineRunner::PersistGraphicsConfig(const GraphicsConfig& gcfg, std::string* error_out) {
    EngineConfig copy;
    {
        std::lock_guard<std::mutex> cl(config_mutex_);
        config_.graphics = gcfg;
        copy = config_;
    }
    if (!config_path_.empty()) {
        return copy.SaveToFile(config_path_, error_out);
    }
    return true;
}

SystemResourceSnapshot EngineRunner::GetSystemMetrics() const {
    std::lock_guard<std::mutex> sl(sys_metrics_mutex_);
    return last_sys_metrics_;
}

std::string EngineRunner::GetTelemetryCsvPath() const {
    std::lock_guard<std::mutex> sl(sys_metrics_mutex_);
    return telemetry_csv_path_;
}

EngineConfig EngineRunner::GetActiveConfig() const {
    std::lock_guard<std::mutex> cl(config_mutex_);
    return config_;
}

std::string EngineRunner::GetConfigPath() const {
    std::lock_guard<std::mutex> cl(config_mutex_);
    return config_path_;
}

bool EngineRunner::UpdateEngineConfig(const EngineConfig& updated_cfg, bool* restart_required_out, std::string* error_out) {
    bool restart_req = false;
    bool clips_changed = false;
    EngineConfig copy = updated_cfg;
    {
        std::lock_guard<std::mutex> cl(config_mutex_);
        restart_req =
            (config_.ipc_bind_address != copy.ipc_bind_address) ||
            (config_.ipc_port != copy.ipc_port) ||
            (config_.backend != copy.backend) ||
            (config_.device_index != copy.device_index) ||
            (config_.sdi_output_channel != copy.sdi_output_channel) ||
            (config_.sdi_output_mirror_channel != copy.sdi_output_mirror_channel) ||
            (config_.sdi_input_channel != copy.sdi_input_channel) ||
            (config_.shared_card_mode != copy.shared_card_mode) ||
            (config_.card_clock_master != copy.card_clock_master) ||
            (config_.shared_live_input_shm != copy.shared_live_input_shm) ||
            (config_.reference_source != copy.reference_source) ||
            (config_.state_file != copy.state_file) ||
            (config_.log_directory != copy.log_directory);
        clips_changed = (config_.clips_directory != copy.clips_directory);
        // Preserve current live graphics config unless explicitly changed elsewhere
        copy.graphics = config_.graphics;
        config_ = copy;
    }

    if (restart_required_out) *restart_required_out = restart_req;

    if (playlist_engine_) {
        playlist_engine_->UpdateRuntimeConfig(copy);
    }
    if (clips_changed && media_library_) {
        media_library_->Start(copy.clips_directory, true);
    }
    if (!config_path_.empty()) {
        if (!copy.SaveToFile(config_path_, error_out)) {
            return false;
        }
        BC_LOG_INFO("EngineRunner", "Saved full engine config to: " + config_path_ +
                                    (restart_req ? " (restart_required=true)" : " (applied live)"));
    }
    return true;
}

void EngineRunner::ResetHealthCounters() {
    if (playlist_engine_) {
        playlist_engine_->ResetHealthCounters();
    }
}

bool EngineRunner::ApplyHardwareConfig(const EngineConfig& updated_cfg, std::string* error_out) {
    BC_LOG_WARN("EngineRunner", "Hot-reconfiguring hardware I/O: backend=" + updated_cfg.backend +
                                " dev=" + std::to_string(updated_cfg.device_index) +
                                " out=SDI" + std::to_string(updated_cfg.sdi_output_channel) +
                                "+SDI" + std::to_string(updated_cfg.sdi_output_mirror_channel) +
                                " in=SDI" + std::to_string(updated_cfg.sdi_input_channel) +
                                "+SDI" + std::to_string(updated_cfg.sdi_input_secondary_channel) +
                                " ref=" + updated_cfg.reference_source);

    EngineConfig next_cfg;
    {
        std::lock_guard<std::mutex> cl(config_mutex_);
        next_cfg = config_;
        next_cfg.backend = updated_cfg.backend;
        next_cfg.device_index = updated_cfg.device_index;
        next_cfg.sdi_output_channel = updated_cfg.sdi_output_channel;
        next_cfg.sdi_output_mirror_channel = updated_cfg.sdi_output_mirror_channel;
        next_cfg.sdi_input_channel = updated_cfg.sdi_input_channel;
        next_cfg.sdi_input_secondary_channel = updated_cfg.sdi_input_secondary_channel;
        next_cfg.reference_source = updated_cfg.reference_source;
        if (!updated_cfg.clips_directory.empty()) next_cfg.clips_directory = updated_cfg.clips_directory;
        if (!updated_cfg.recordings_directory.empty()) next_cfg.recordings_directory = updated_cfg.recordings_directory;
    }

    std::lock_guard<std::mutex> hl(hw_mutex_);
    if (hardware_) {
        hardware_->Stop();
        hardware_->Shutdown();
        hardware_.reset();
    }

    auto new_hw = CreateVideoIOBackend(next_cfg.backend);
    std::string hw_err;
    if (!new_hw->Initialize(next_cfg, playlist_engine_->Pool(), &hw_err)) {
        if (error_out) *error_out = "Hardware init failed: " + hw_err;
        BC_LOG_ERROR("EngineRunner", "Hot-reconfigure failed (" + hw_err + "); falling back to VirtualSDI.");
        new_hw = CreateVideoIOBackend("virtual");
        new_hw->Initialize(next_cfg, playlist_engine_->Pool(), nullptr);
        new_hw->Start(
            [this](int64_t seq) { return playlist_engine_->PullProgramFrame(seq); },
            [this](MediaFramePtr f) { playlist_engine_->PushCapturedFrame(std::move(f)); },
            nullptr);
        hardware_ = std::move(new_hw);
        return false;
    }

    if (!new_hw->Start(
            [this](int64_t seq) { return playlist_engine_->PullProgramFrame(seq); },
            [this](MediaFramePtr f) { playlist_engine_->PushCapturedFrame(std::move(f)); },
            &hw_err)) {
        if (error_out) *error_out = "Hardware start failed: " + hw_err;
        return false;
    }

    hardware_ = std::move(new_hw);

    {
        std::lock_guard<std::mutex> cl(config_mutex_);
        bool clips_changed = (config_.clips_directory != next_cfg.clips_directory);
        config_ = next_cfg;
        if (!config_path_.empty()) {
            std::string save_err;
            if (!config_.SaveToFile(config_path_, &save_err)) {
                BC_LOG_WARN("EngineRunner", "Could not persist updated config: " + save_err);
            } else {
                BC_LOG_INFO("EngineRunner", "Saved updated hardware config to: " + config_path_);
            }
        }
        if (clips_changed && media_library_) {
            media_library_->Start(config_.clips_directory, true);
        }
    }

    BC_LOG_INFO("EngineRunner", "Hardware hot-reconfigure completed cleanly.");
    return true;
}

void EngineRunner::HealthAuditLoop() {
    uint64_t prev_hw_out_drops = 0;
    uint64_t prev_hw_in_drops = 0;
    int tick = 0;

    while (running_.load(std::memory_order_acquire)) {
        for (int i = 0; i < 50 && running_.load(std::memory_order_acquire); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(100)); // 5-second cadence
        }
        if (!running_.load(std::memory_order_acquire)) break;

        SystemResourceSnapshot sys = sys_metrics_monitor_.Sample();
        EngineTelemetry tel = playlist_engine_ ? playlist_engine_->GetTelemetry() : EngineTelemetry{};
        HardwareStatus hw = GetHardwareStatus();

        // Instant alarm logging if AJA/DeckLink hardware dropped ANY frame!
        if (hw.output_dropped_frames > prev_hw_out_drops) {
            uint64_t delta = hw.output_dropped_frames - prev_hw_out_drops;
            BC_LOG_ERROR("HardwareHealth", "SDI_OUTPUT_FRAME_DROP delta=+" + std::to_string(delta) +
                                           " total=" + std::to_string(hw.output_dropped_frames) +
                                           " clip=" + tel.active_item_title +
                                           " tc=" + tel.program_tc.ToString());
            prev_hw_out_drops = hw.output_dropped_frames;
        }
        if (hw.input_dropped_frames > prev_hw_in_drops) {
            uint64_t delta = hw.input_dropped_frames - prev_hw_in_drops;
            BC_LOG_WARN("HardwareHealth", "SDI_INPUT_FRAME_DROP delta=+" + std::to_string(delta) +
                                          " total=" + std::to_string(hw.input_dropped_frames));
            prev_hw_in_drops = hw.input_dropped_frames;
        }

        // Write machine-readable 5-second soak-test CSV row (logs\telemetry_YYYY-MM-DD.csv)
        auto now = std::chrono::system_clock::now();
        std::time_t tt = std::chrono::system_clock::to_time_t(now);
        std::tm tm_local{};
#ifdef _WIN32
        localtime_s(&tm_local, &tt);
#else
        localtime_r(&tt, &tm_local);
#endif
        char date_buf[16];
        std::snprintf(date_buf, sizeof(date_buf), "%04d-%02d-%02d",
                      tm_local.tm_year + 1900, tm_local.tm_mon + 1, tm_local.tm_mday);
        char ts_buf[32];
        std::snprintf(ts_buf, sizeof(ts_buf), "%04d-%02d-%02d %02d:%02d:%02d",
                      tm_local.tm_year + 1900, tm_local.tm_mon + 1, tm_local.tm_mday,
                      tm_local.tm_hour, tm_local.tm_min, tm_local.tm_sec);

        std::string log_dir;
        {
            std::lock_guard<std::mutex> cl(config_mutex_);
            log_dir = config_.log_directory;
        }
        std::filesystem::path day_dir = std::filesystem::path(log_dir) / date_buf;
        std::filesystem::path csv_path = day_dir / "telemetry.csv";
        {
            std::lock_guard<std::mutex> sl(sys_metrics_mutex_);
            last_sys_metrics_ = sys;
            telemetry_csv_path_ = csv_path.string();
        }

        std::error_code ec;
        std::filesystem::create_directories(day_dir, ec);
        bool write_header = !std::filesystem::exists(csv_path, ec) || (std::filesystem::file_size(csv_path, ec) == 0);
        std::ofstream csv(csv_path, std::ios::out | std::ios::app);
        if (csv.is_open()) {
            if (write_header) {
                csv << "timestamp,transport,active_clip,program_tc,program_frames,hw_out_drops,hw_bad_xfers,underruns,"
                       "gapless_switches,buf_depth,buf_cap,audio_shortfalls,audio_silence_frames,audio_clip_frames,"
                       "pgm_ch1_db,pgm_ch2_db,sdi_in_locked,sdi_in_drops,genlock_locked,ref_source,ref_format,genlock_unlocks,"
                       "proc_cpu_pct,sys_cpu_pct,proc_ram_mb,proc_priv_mb,sys_ram_used_mb,"
                       "pool_in_use,pool_overflows,avg_decode_ms,max_decode_ms\n";
            }
            const char* tstate = (tel.transport_state == TransportState::Playing) ? "PLAYING" :
                                 (tel.transport_state == TransportState::Paused) ? "PAUSED" : "STOPPED";
            csv << ts_buf << ',' << tstate << ",\"" << tel.active_item_title << "\","
                << tel.program_tc.ToString() << ',' << tel.total_program_frames << ','
                << hw.output_dropped_frames << ',' << hw.output_bad_xfers << ',' << tel.underrun_frames << ','
                << tel.gapless_switches << ',' << tel.playout_buffer_depth << ',' << tel.playout_buffer_capacity << ','
                << tel.audio_shortfall_frames << ',' << tel.audio_silence_frames << ',' << tel.audio_clip_frames << ','
                << std::fixed << std::setprecision(1) << tel.program_vu_dbfs[0] << ',' << tel.program_vu_dbfs[1] << ','
                << (hw.sdi_input_locked ? 1 : 0) << ',' << hw.input_dropped_frames << ','
                << (hw.genlock_locked ? 1 : 0) << ",\"" << hw.reference_source_active << "\",\"" << hw.reference_format << "\","
                << hw.genlock_unlock_events << ','
                << std::setprecision(2) << sys.process_cpu_percent << ',' << sys.system_cpu_percent << ','
                << std::setprecision(1) << sys.process_ram_mb << ',' << sys.process_private_mb << ',' << sys.system_ram_used_mb << ','
                << tel.frame_pool_in_use << ',' << tel.frame_pool_overflows << ','
                << std::setprecision(2) << tel.avg_decode_ms << ',' << tel.max_decode_ms << '\n';
            csv.flush();
        }

        // Every 60 seconds log a concise, clean broadcast soak-test summary (5s detail goes to telemetry.csv)
        if ((++tick % 12) == 0) {
            std::ostringstream oss;
            oss << std::fixed << std::setprecision(1)
                << "Kare=" << tel.total_program_frames
                << " | Drop=" << hw.output_dropped_frames << "(DMA:" << hw.output_bad_xfers << ")"
                << " Underrun=" << tel.underrun_frames
                << " SesKaybi=" << tel.audio_shortfall_frames
                << " | Ref=" << hw.reference_source_active << "(" << hw.reference_format << ",Kopma:" << hw.genlock_unlock_events << ")"
                << " | Buf=" << tel.playout_buffer_depth << "/" << tel.playout_buffer_capacity
                << " Dec=" << std::setprecision(2) << tel.avg_decode_ms << "ms"
                << " | CPU=" << std::setprecision(1) << sys.process_cpu_percent << "%"
                << " RAM=" << sys.process_ram_mb << "MB"
                << " Pool=" << tel.frame_pool_in_use << "/" << tel.frame_pool_capacity;
            BC_LOG_INFO("HealthMonitor", oss.str());
        }
    }
}

} // namespace broadcast
