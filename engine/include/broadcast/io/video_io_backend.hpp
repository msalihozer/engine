#pragma once

#include "broadcast/core/config.hpp"
#include "broadcast/core/frame_pool.hpp"
#include "broadcast/core/types.hpp"

#include <cstdint>
#include <functional>
#include <memory>
#include <string>
#include <vector>

namespace broadcast {

struct SdiPortInfo {
    int port_number = 1;           // 1..8
    std::string direction;         // "OUT" | "IN" | "UNUSED"
    std::string role;              // "Program Out" | "Mirror Out" | "Live/Ingest In" | "Secondary In"
    std::string signal_format;     // e.g. "1080i50" or "No Signal"
    bool locked = false;
};

struct DetectedDeviceInfo {
    std::string backend;           // "aja" | "decklink" | "virtual"
    int device_index = 0;
    std::string display_name;      // e.g. "Corvid44 - 0"
    std::string serial_number;
    int num_sdi_ports = 4;
    bool bidirectional_sdi = true;
    std::vector<SdiPortInfo> ports;
};

struct HardwareStatus {
    std::string backend_name;      // "VirtualSDI" | "AJA NTV2" | "Blackmagic DeckLink"
    std::string device_name;       // e.g., "AJA Corvid 44" / "Virtual 1080i50 SDI"
    bool initialized = false;
    bool running = false;
    bool genlock_locked = false;
    std::string reference_source_active; // e.g. "External", "FreeRun", "SDI In 3"
    std::string reference_format;        // e.g. "1080i50", "625i50", "No Signal"
    bool reference_rate_match = true;    // True if ref frequency matches playout standard (50Hz)
    uint64_t genlock_unlock_events = 0;  // Count of Genlock lock-loss transitions
    bool sdi_input_locked = false;
    std::string sdi_input_format;
    bool bypass_relay_engaged = false;
    uint64_t output_frames = 0;
    uint64_t output_dropped_frames = 0;
    uint64_t output_bad_xfers = 0;
    uint64_t input_frames = 0;
    uint64_t input_dropped_frames = 0;
    double avg_frame_jitter_ms = 0.0;
    double max_frame_jitter_ms = 0.0;
    double temperature_c = 0.0;
    std::string last_error;
    std::vector<SdiPortInfo> sdi_ports;
};

class IVideoIOBackend {
public:
    using OutputPullCallback = std::function<MediaFramePtr(int64_t output_seq)>;
    using InputPushCallback = std::function<void(MediaFramePtr frame)>;

    virtual ~IVideoIOBackend() = default;

    virtual bool Initialize(const EngineConfig& config, std::shared_ptr<FramePool> pool, std::string* error_out = nullptr) = 0;
    virtual bool Start(OutputPullCallback on_output_pull, InputPushCallback on_input_push, std::string* error_out = nullptr) = 0;
    virtual void Stop() = 0;
    virtual void Shutdown() = 0;

    virtual bool SetBypassRelay(bool engage) = 0;
    virtual HardwareStatus GetStatus() const = 0;
};

std::unique_ptr<IVideoIOBackend> CreateVideoIOBackend(const std::string& backend_type);
std::vector<DetectedDeviceInfo> EnumerateVideoDevices();

} // namespace broadcast
