#include "broadcast/core/config.hpp"
#include "broadcast/core/json.hpp"

#include <fstream>
#include <sstream>

namespace broadcast {

EngineConfig EngineConfig::LoadFromFile(const std::string& path, std::string* error_out) {
    EngineConfig cfg;
    std::ifstream ifs(path);
    if (!ifs.is_open()) {
        if (error_out) *error_out = "Could not open config file: " + path;
        return cfg;
    }

    std::ostringstream oss;
    oss << ifs.rdbuf();

    JsonValue root;
    std::string parse_err;
    if (!JsonValue::Parse(oss.str(), root, &parse_err)) {
        if (error_out) *error_out = "Config JSON parse error: " + parse_err;
        return cfg;
    }

    if (const auto* eng = root.Find("engine")) {
        if (auto* v = eng->Find("node_id")) cfg.node_id = v->AsString(cfg.node_id);
        if (auto* v = eng->Find("role")) cfg.role = v->AsString(cfg.role);
        int audio_ch = 8;
        if (auto* v = eng->Find("audio_channels")) audio_ch = static_cast<int>(v->AsInt(8));
        std::string std_name = "1080i50";
        if (auto* v = eng->Find("video_standard")) std_name = v->AsString("1080i50");
        cfg.format = VideoFormatSpec::FromString(std_name, audio_ch);
        if (auto* v = eng->Find("clips_directory")) cfg.clips_directory = v->AsString(cfg.clips_directory);
        if (auto* v = eng->Find("recordings_directory")) cfg.recordings_directory = v->AsString(cfg.recordings_directory);
        if (auto* v = eng->Find("state_file")) cfg.state_file = v->AsString(cfg.state_file);
        if (auto* v = eng->Find("log_directory")) cfg.log_directory = v->AsString(cfg.log_directory);
        if (auto* v = eng->Find("log_level")) cfg.log_level = v->AsString(cfg.log_level);
    }

    if (const auto* hw = root.Find("hardware")) {
        if (auto* v = hw->Find("backend")) cfg.backend = v->AsString(cfg.backend);
        if (auto* v = hw->Find("device_index")) cfg.device_index = static_cast<int>(v->AsInt(cfg.device_index));
        if (auto* v = hw->Find("sdi_output_channel")) cfg.sdi_output_channel = static_cast<int>(v->AsInt(cfg.sdi_output_channel));
        if (auto* v = hw->Find("sdi_output_mirror_channel")) cfg.sdi_output_mirror_channel = static_cast<int>(v->AsInt(cfg.sdi_output_mirror_channel));
        if (auto* v = hw->Find("sdi_input_channel")) cfg.sdi_input_channel = static_cast<int>(v->AsInt(cfg.sdi_input_channel));
        if (auto* v = hw->Find("sdi_input_secondary_channel")) cfg.sdi_input_secondary_channel = static_cast<int>(v->AsInt(cfg.sdi_input_secondary_channel));
        if (auto* v = hw->Find("reference_source")) cfg.reference_source = v->AsString(cfg.reference_source);
        if (auto* v = hw->Find("pixel_format")) {
            cfg.format.pixel_format = (v->AsString("UYVY") == "V210") ? PixelFormat::V210_10BIT : PixelFormat::UYVY_8BIT;
        }
        if (auto* v = hw->Find("bypass_relay_on_shutdown")) cfg.bypass_relay_on_shutdown = v->AsBool(cfg.bypass_relay_on_shutdown);
        if (auto* v = hw->Find("playout_ring_frames")) cfg.playout_ring_frames = static_cast<int>(v->AsInt(cfg.playout_ring_frames));
        if (auto* v = hw->Find("capture_ring_frames")) cfg.capture_ring_frames = static_cast<int>(v->AsInt(cfg.capture_ring_frames));
        if (auto* v = hw->Find("preroll_frames")) cfg.preroll_frames = static_cast<int>(v->AsInt(cfg.preroll_frames));
    }

    if (const auto* ing = root.Find("ingest")) {
        if (auto* v = ing->Find("profile")) cfg.ingest_profile = v->AsString(cfg.ingest_profile);
        if (auto* v = ing->Find("video_bitrate_bps")) cfg.ingest_video_bitrate_bps = v->AsInt(cfg.ingest_video_bitrate_bps);
        if (auto* v = ing->Find("gop_size")) cfg.ingest_gop_size = static_cast<int>(v->AsInt(cfg.ingest_gop_size));
        if (auto* v = ing->Find("b_frames")) cfg.ingest_b_frames = static_cast<int>(v->AsInt(cfg.ingest_b_frames));
        if (auto* v = ing->Find("audio_channels")) cfg.ingest_audio_channels = static_cast<int>(v->AsInt(cfg.ingest_audio_channels));
        if (auto* v = ing->Find("audio_bit_depth")) cfg.ingest_audio_bit_depth = static_cast<int>(v->AsInt(cfg.ingest_audio_bit_depth));
        if (auto* v = ing->Find("segment_minutes")) cfg.ingest_segment_minutes = static_cast<int>(v->AsInt(cfg.ingest_segment_minutes));
        if (auto* v = ing->Find("default_source")) cfg.ingest_default_source = v->AsString(cfg.ingest_default_source);
    }

    if (const auto* fs = root.Find("failsafe")) {
        if (auto* v = fs->Find("mode")) cfg.failsafe_mode = v->AsString(cfg.failsafe_mode);
        if (auto* v = fs->Find("tone_enabled")) cfg.failsafe_tone_enabled = v->AsBool(cfg.failsafe_tone_enabled);
        if (auto* v = fs->Find("auto_resume_state")) cfg.auto_resume_state = v->AsBool(cfg.auto_resume_state);
        if (auto* v = fs->Find("decode_timeout_ms")) cfg.decode_timeout_ms = static_cast<int>(v->AsInt(cfg.decode_timeout_ms));
    }

    if (const auto* ipc = root.Find("ipc")) {
        if (auto* v = ipc->Find("bind_address")) cfg.ipc_bind_address = v->AsString(cfg.ipc_bind_address);
        if (auto* v = ipc->Find("port")) cfg.ipc_port = static_cast<int>(v->AsInt(cfg.ipc_port));
        if (auto* v = ipc->Find("preview_shared_memory")) cfg.preview_shared_memory = v->AsString(cfg.preview_shared_memory);
        if (auto* v = ipc->Find("preview_width")) cfg.preview_width = static_cast<int>(v->AsInt(cfg.preview_width));
        if (auto* v = ipc->Find("preview_height")) cfg.preview_height = static_cast<int>(v->AsInt(cfg.preview_height));
    }

    return cfg;
}

} // namespace broadcast
