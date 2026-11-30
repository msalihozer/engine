#pragma once

#include <cstdint>
#include <string>

namespace broadcast {

struct SystemResourceSnapshot {
    double process_cpu_percent = 0.0;
    double system_cpu_percent = 0.0;
    double process_ram_mb = 0.0;
    double process_private_mb = 0.0;
    double system_ram_used_mb = 0.0;
    double system_ram_total_mb = 0.0;
    uint64_t uptime_seconds = 0;
};

// Low-overhead Windows CPU & Memory monitor (Win32 GetProcessTimes / GetSystemTimes / PSAPI).
class SystemMetricsMonitor {
public:
    SystemMetricsMonitor();
    SystemResourceSnapshot Sample();

private:
    uint64_t start_epoch_sec_ = 0;
    uint64_t prev_proc_kernel_ = 0;
    uint64_t prev_proc_user_ = 0;
    uint64_t prev_sys_idle_ = 0;
    uint64_t prev_sys_kernel_ = 0;
    uint64_t prev_sys_user_ = 0;
    int cpu_cores_ = 1;
    bool initialized_ = false;
};

} // namespace broadcast
