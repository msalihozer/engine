#include "broadcast/core/system_metrics.hpp"

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <psapi.h>
#endif

#include <algorithm>
#include <chrono>

namespace broadcast {

namespace {
#ifdef _WIN32
uint64_t FileTimeToU64(const FILETIME& ft) {
    return (static_cast<uint64_t>(ft.dwHighDateTime) << 32) | static_cast<uint64_t>(ft.dwLowDateTime);
}
#endif
} // namespace

SystemMetricsMonitor::SystemMetricsMonitor() {
    start_epoch_sec_ = static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::seconds>(
            std::chrono::steady_clock::now().time_since_epoch()).count());
#ifdef _WIN32
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    cpu_cores_ = std::max(1, static_cast<int>(si.dwNumberOfProcessors));
#endif
    Sample(); // Prime baseline deltas
}

SystemResourceSnapshot SystemMetricsMonitor::Sample() {
    SystemResourceSnapshot snap;
    uint64_t now_sec = static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::seconds>(
            std::chrono::steady_clock::now().time_since_epoch()).count());
    snap.uptime_seconds = (now_sec >= start_epoch_sec_) ? (now_sec - start_epoch_sec_) : 0;

#ifdef _WIN32
    FILETIME ft_idle{}, ft_sys_k{}, ft_sys_u{};
    FILETIME ft_create{}, ft_exit{}, ft_proc_k{}, ft_proc_u{};
    if (GetSystemTimes(&ft_idle, &ft_sys_k, &ft_sys_u) &&
        GetProcessTimes(GetCurrentProcess(), &ft_create, &ft_exit, &ft_proc_k, &ft_proc_u)) {
        uint64_t cur_idle = FileTimeToU64(ft_idle);
        uint64_t cur_sys_k = FileTimeToU64(ft_sys_k);
        uint64_t cur_sys_u = FileTimeToU64(ft_sys_u);
        uint64_t cur_proc_k = FileTimeToU64(ft_proc_k);
        uint64_t cur_proc_u = FileTimeToU64(ft_proc_u);

        if (initialized_) {
            uint64_t d_sys_total = (cur_sys_k - prev_sys_kernel_) + (cur_sys_u - prev_sys_user_);
            uint64_t d_sys_idle = cur_idle - prev_sys_idle_;
            uint64_t d_proc = (cur_proc_k - prev_proc_kernel_) + (cur_proc_u - prev_proc_user_);

            if (d_sys_total > 0) {
                double sys_busy = static_cast<double>(d_sys_total > d_sys_idle ? (d_sys_total - d_sys_idle) : 0);
                snap.system_cpu_percent = std::clamp(100.0 * sys_busy / static_cast<double>(d_sys_total), 0.0, 100.0);
                snap.process_cpu_percent = std::clamp(100.0 * static_cast<double>(d_proc) / static_cast<double>(d_sys_total), 0.0, 100.0);
            }
        }
        prev_sys_idle_ = cur_idle;
        prev_sys_kernel_ = cur_sys_k;
        prev_sys_user_ = cur_sys_u;
        prev_proc_kernel_ = cur_proc_k;
        prev_proc_user_ = cur_proc_u;
        initialized_ = true;
    }

    PROCESS_MEMORY_COUNTERS_EX pmc{};
    if (GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pmc), sizeof(pmc))) {
        snap.process_ram_mb = static_cast<double>(pmc.WorkingSetSize) / (1024.0 * 1024.0);
        snap.process_private_mb = static_cast<double>(pmc.PrivateUsage) / (1024.0 * 1024.0);
    }

    MEMORYSTATUSEX ms{};
    ms.dwLength = sizeof(ms);
    if (GlobalMemoryStatusEx(&ms)) {
        snap.system_ram_total_mb = static_cast<double>(ms.ullTotalPhys) / (1024.0 * 1024.0);
        snap.system_ram_used_mb = static_cast<double>(ms.ullTotalPhys - ms.ullAvailPhys) / (1024.0 * 1024.0);
    }
#endif

    return snap;
}

} // namespace broadcast
