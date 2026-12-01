#include "broadcast/io/virtual_backend.hpp"
#include "broadcast/core/logger.hpp"
#include "broadcast/scheduler/failsafe_generator.hpp"

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <avrt.h>
#endif

#include <algorithm>
#include <chrono>
#include <cmath>

namespace broadcast {

VirtualVideoIOBackend::~VirtualVideoIOBackend() {
    Shutdown();
}

bool VirtualVideoIOBackend::Initialize(const EngineConfig& config, std::shared_ptr<FramePool> pool, std::string* /*error_out*/) {
    config_ = config;
    pool_ = std::move(pool);
    initialized_.store(true, std::memory_order_release);

    std::lock_guard<std::mutex> lock(status_mutex_);
    status_ = HardwareStatus{};
    status_.backend_name = "VirtualSDI";
    status_.device_name = "Virtual Broadcast SDI (" + config_.format.StandardName() + ")";
    status_.initialized = true;
    status_.genlock_locked = true;
    status_.reference_source_active = "FreeRun";
    status_.reference_format = config_.format.StandardName();
    status_.reference_rate_match = true;
    status_.sdi_input_locked = true;
    status_.sdi_input_format = config_.format.StandardName();
    status_.temperature_c = 38.0;
    status_.sdi_ports = {
        SdiPortInfo{1, "OUT", "Program Out", config_.format.StandardName(), true},
        SdiPortInfo{2, "OUT", "Mirror Out", config_.format.StandardName(), true},
        SdiPortInfo{3, "IN", "Live/Ingest In", config_.format.StandardName(), true},
        SdiPortInfo{4, "IN", "Secondary In", "No Signal", false}
    };

    BC_LOG_INFO("VirtualSDI", "Initialized virtual 1080i50 SDI I/O backend.");
    return true;
}

bool VirtualVideoIOBackend::Start(OutputPullCallback on_output_pull, InputPushCallback on_input_push, std::string* error_out) {
    if (!initialized_.load(std::memory_order_acquire)) {
        if (error_out) *error_out = "VirtualVideoIOBackend not initialized";
        return false;
    }
    if (running_.load(std::memory_order_acquire)) return true;

    output_cb_ = std::move(on_output_pull);
    input_cb_ = std::move(on_input_push);
    running_.store(true, std::memory_order_release);

    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_.running = true;
    }

    clock_thread_ = std::thread(&VirtualVideoIOBackend::ClockLoop, this);
    BC_LOG_INFO("VirtualSDI", "Hardware clock started (" + std::to_string(config_.format.fps_num) + "/" +
                              std::to_string(config_.format.fps_den) + " fps).");
    return true;
}

void VirtualVideoIOBackend::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel)) return;
    if (clock_thread_.joinable()) {
        clock_thread_.join();
    }
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.running = false;
    BC_LOG_INFO("VirtualSDI", "Hardware clock stopped.");
}

void VirtualVideoIOBackend::Shutdown() {
    Stop();
    initialized_.store(false, std::memory_order_release);
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.initialized = false;
}

bool VirtualVideoIOBackend::SetBypassRelay(bool engage) {
    bypass_engaged_.store(engage, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_.bypass_relay_engaged = engage;
    }
    BC_LOG_WARN("VirtualSDI", std::string("Virtual SDI Bypass Relay ") + (engage ? "ENGAGED" : "RELEASED"));
    return true;
}

HardwareStatus VirtualVideoIOBackend::GetStatus() const {
    std::lock_guard<std::mutex> lock(status_mutex_);
    return status_;
}

void VirtualVideoIOBackend::ClockLoop() {
#ifdef _WIN32
    // Boost real-time broadcast thread priority via Windows MMCSS ("Pro Audio")
    DWORD mmcss_task_idx = 0;
    HANDLE mmcss_handle = AvSetMmThreadCharacteristicsW(L"Pro Audio", &mmcss_task_idx);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);

    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) {
        // Fallback for Windows Server 2016 / earlier builds without HIGH_RESOLUTION flag
        timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
    }
    LARGE_INTEGER qpc_freq{};
    QueryPerformanceFrequency(&qpc_freq);
    LARGE_INTEGER start_qpc{};
    QueryPerformanceCounter(&start_qpc);
#endif

    const int64_t frame_ns = config_.format.frame_duration_ns();
    const int fps = config_.format.fps_num / std::max(1, config_.format.fps_den);
    int64_t seq = 0;
    double jitter_sum_ms = 0.0;
    double max_jitter_ms = 0.0;
    uint64_t dropped = 0;

    auto t0 = std::chrono::steady_clock::now();

    while (running_.load(std::memory_order_acquire)) {
        // 1. Synthesize incoming Virtual SDI signal (Live Feed) and push to engine capture path
        if (input_cb_ && pool_) {
            auto cap_frame = pool_->Acquire();
            cap_frame->timecode = Timecode::FromFrameCount(seq + 3600LL * fps, fps); // starts at 01:00:00:00
            cap_frame->frame_index = seq;
            FailsafeGenerator::FillEbuColorBars(
                *cap_frame,
                true, // 1kHz -18 dBFS EBU test tone on Ch1-2
                seq,
                "LIVE SDI IN  " + cap_frame->timecode.ToString());
            cap_frame->source = FrameSource::LiveSdi;
            cap_frame->source_label = "VIRTUAL SDI IN";
            input_cb_(std::move(cap_frame));
        }

        // 2. Pull Program Output frame from PlaylistEngine
        if (output_cb_) {
            MediaFramePtr out_frame = output_cb_(seq);
            (void)out_frame; // On real hardware this DMA-transfers to AJA/DeckLink FIFO
        }

        seq++;

        // 3. Sleep accurately until next hardware frame tick (zero cumulative drift)
        auto target_tp = t0 + std::chrono::nanoseconds(seq * frame_ns);
        auto now_tp = std::chrono::steady_clock::now();
        auto remain_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(target_tp - now_tp).count();

        if (remain_ns > 0) {
#ifdef _WIN32
            if (timer && remain_ns > 1500000LL) {
                LARGE_INTEGER due{};
                due.QuadPart = -((remain_ns - 500000LL) / 100LL); // 100ns units, wake 0.5ms early
                SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE);
                WaitForSingleObject(timer, INFINITE);
            }
#endif
            while (std::chrono::steady_clock::now() < target_tp && running_.load(std::memory_order_acquire)) {
                std::this_thread::yield();
            }
        } else if (remain_ns < -frame_ns) {
            dropped++;
        }

        auto actual_tp = std::chrono::steady_clock::now();
        double jitter_ms = std::abs(std::chrono::duration<double, std::milli>(actual_tp - target_tp).count());
        jitter_sum_ms += jitter_ms;
        if (jitter_ms > max_jitter_ms) max_jitter_ms = jitter_ms;

        if ((seq & 7) == 0) {
            std::lock_guard<std::mutex> lock(status_mutex_);
            status_.output_frames = static_cast<uint64_t>(seq);
            status_.input_frames = static_cast<uint64_t>(seq);
            status_.output_dropped_frames = dropped;
            status_.avg_frame_jitter_ms = jitter_sum_ms / static_cast<double>(seq);
            status_.max_frame_jitter_ms = max_jitter_ms;
        }
    }

#ifdef _WIN32
    if (timer) CloseHandle(timer);
    if (mmcss_handle) AvRevertMmThreadCharacteristics(mmcss_handle);
#endif
}

} // namespace broadcast
