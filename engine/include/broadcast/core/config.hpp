#pragma once

#include "broadcast/core/types.hpp"
#include "broadcast/graphics/overlay_compositor.hpp"

#include <string>

namespace broadcast {

struct EngineConfig {
    // Engine identity & media paths
    std::string node_id = "master-01";
    std::string role = "master"; // "master" | "backup"
    VideoFormatSpec format = VideoFormatSpec::FromString("1080i50", 8);
    std::string clips_directory = "D:\\Clips";
    std::string recordings_directory = "D:\\Recordings";
    std::string state_file = "state\\playlist_state.json";
    std::string log_directory = "logs";
    std::string log_level = "INFO";

    // Hardware I/O (AJA Corvid44 broadcast layout: SDI 1=HD OUT, SDI 2=WAY OUT, SDI 3=LIVE IN, SDI 4=unused)
    std::string backend = "virtual"; // "virtual" | "aja" | "decklink"
    int device_index = 0;
    int sdi_output_channel = 1;
    int sdi_output_mirror_channel = 0; // 0 = dedicated channel (free SDI 2 for Channel 2); 2 = mirror Program Out to SDI 2
    int sdi_input_channel = 3;
    int sdi_input_secondary_channel = 0; // 0 = leave SDI 4 untouched; 4 = explicitly set SDI 4 as IN
    bool shared_card_mode = false;       // true = non-destructive multi-channel sharing of one AJA Corvid44 card
    bool card_clock_master = true;       // true = Channel 1 (HD) configures reference/multi-format; false = Channel 2 (WAY)
    std::string shared_live_input_shm;   // e.g. "Global\\BroadcastEngine_LiveSdi3_v1" to share SDI 3 live input HD -> WAY
    std::string reference_source = "external"; // "external" | "freerun" | "sdi_in"
    bool bypass_relay_on_shutdown = true;
    int playout_ring_frames = 32;
    int capture_ring_frames = 32;
    int preroll_frames = 125; // 5 seconds at 25fps

    // Ingest MXF OP1a XDCAM HD422
    std::string ingest_profile = "xdcam_hd422_50m";
    int64_t ingest_video_bitrate_bps = 50000000;
    int ingest_gop_size = 12;
    int ingest_b_frames = 2;
    int ingest_audio_channels = 8;
    int ingest_audio_bit_depth = 24;
    int ingest_segment_minutes = 60;
    std::string ingest_default_source = "sdi_in"; // "sdi_in" | "program"

    // Failsafe & Self-Healing Broadcast Watchdog
    std::string failsafe_mode = "ebu_bars"; // "ebu_bars" | "black" | "slate"
    std::string failsafe_clip_path = "D:\\Clips\\SEMERKAND_intro_v3_2014.mxf";
    bool failsafe_tone_enabled = false;
    bool auto_resume_state = true;
    int decode_timeout_ms = 200;
    int black_alarm_sec = 10;
    int black_autoskip_sec = 32;
    int black_with_audio_autoskip_sec = 40;
    int freeze_alarm_sec = 10;
    int freeze_autoskip_sec = 32;
    int freeze_with_audio_warn_sec = 60;
    int decode_stall_alarm_ms = 1500;
    int decode_stall_autoskip_ms = 3000;
    int silence_alarm_sec = 10;
    bool auto_skip_on_fault = true;

    // IPC
    std::string ipc_bind_address = "127.0.0.1";
    int ipc_port = 9550;
    std::string preview_shared_memory = "Local\\BroadcastEngine_Preview_v1";
    int preview_width = 640;
    int preview_height = 360;

    // Broadcast Graphics / CG Overlays (Logo, Clock, HTML/Imsakiye)
    GraphicsConfig graphics;

    static EngineConfig LoadFromFile(const std::string& path, std::string* error_out = nullptr);
    bool SaveToFile(const std::string& path, std::string* error_out = nullptr) const;
};

} // namespace broadcast
