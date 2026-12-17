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
        if (auto* v = hw->Find("shared_card_mode")) cfg.shared_card_mode = v->AsBool(cfg.shared_card_mode);
        if (auto* v = hw->Find("card_clock_master")) cfg.card_clock_master = v->AsBool(cfg.card_clock_master);
        if (auto* v = hw->Find("shared_live_input_shm")) cfg.shared_live_input_shm = v->AsString(cfg.shared_live_input_shm);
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
        if (auto* v = fs->Find("clip_path")) cfg.failsafe_clip_path = v->AsString(cfg.failsafe_clip_path);
        if (auto* v = fs->Find("tone_enabled")) cfg.failsafe_tone_enabled = v->AsBool(cfg.failsafe_tone_enabled);
        if (auto* v = fs->Find("auto_resume_state")) cfg.auto_resume_state = v->AsBool(cfg.auto_resume_state);
        if (auto* v = fs->Find("decode_timeout_ms")) cfg.decode_timeout_ms = static_cast<int>(v->AsInt(cfg.decode_timeout_ms));
        if (auto* v = fs->Find("black_alarm_sec")) cfg.black_alarm_sec = static_cast<int>(v->AsInt(cfg.black_alarm_sec));
        if (auto* v = fs->Find("black_autoskip_sec")) cfg.black_autoskip_sec = static_cast<int>(v->AsInt(cfg.black_autoskip_sec));
        if (auto* v = fs->Find("black_with_audio_autoskip_sec")) cfg.black_with_audio_autoskip_sec = static_cast<int>(v->AsInt(cfg.black_with_audio_autoskip_sec));
        if (auto* v = fs->Find("freeze_alarm_sec")) cfg.freeze_alarm_sec = static_cast<int>(v->AsInt(cfg.freeze_alarm_sec));
        if (auto* v = fs->Find("freeze_autoskip_sec")) cfg.freeze_autoskip_sec = static_cast<int>(v->AsInt(cfg.freeze_autoskip_sec));
        if (auto* v = fs->Find("freeze_with_audio_warn_sec")) cfg.freeze_with_audio_warn_sec = static_cast<int>(v->AsInt(cfg.freeze_with_audio_warn_sec));
        if (auto* v = fs->Find("decode_stall_alarm_ms")) cfg.decode_stall_alarm_ms = static_cast<int>(v->AsInt(cfg.decode_stall_alarm_ms));
        if (auto* v = fs->Find("decode_stall_autoskip_ms")) cfg.decode_stall_autoskip_ms = static_cast<int>(v->AsInt(cfg.decode_stall_autoskip_ms));
        if (auto* v = fs->Find("silence_alarm_sec")) cfg.silence_alarm_sec = static_cast<int>(v->AsInt(cfg.silence_alarm_sec));
        if (auto* v = fs->Find("auto_skip_on_fault")) cfg.auto_skip_on_fault = v->AsBool(cfg.auto_skip_on_fault);
    }

    if (const auto* ipc = root.Find("ipc")) {
        if (auto* v = ipc->Find("bind_address")) cfg.ipc_bind_address = v->AsString(cfg.ipc_bind_address);
        if (auto* v = ipc->Find("port")) cfg.ipc_port = static_cast<int>(v->AsInt(cfg.ipc_port));
        if (auto* v = ipc->Find("preview_shared_memory")) cfg.preview_shared_memory = v->AsString(cfg.preview_shared_memory);
        if (auto* v = ipc->Find("preview_width")) cfg.preview_width = static_cast<int>(v->AsInt(cfg.preview_width));
        if (auto* v = ipc->Find("preview_height")) cfg.preview_height = static_cast<int>(v->AsInt(cfg.preview_height));
    }

    if (const auto* gfx = root.Find("graphics")) {
        if (auto* v = gfx->Find("show_on_standby")) cfg.graphics.show_on_standby = v->AsBool(cfg.graphics.show_on_standby);
        if (const auto* lg = gfx->Find("logo")) {
            if (auto* v = lg->Find("enabled")) cfg.graphics.logo.enabled = v->AsBool(cfg.graphics.logo.enabled);
            if (auto* v = lg->Find("logo_directory")) cfg.graphics.logo.logo_directory = v->AsString(cfg.graphics.logo.logo_directory);
            if (auto* v = lg->Find("file_path")) cfg.graphics.logo.file_path = v->AsString(cfg.graphics.logo.file_path);
            if (auto* v = lg->Find("offset_x")) cfg.graphics.logo.offset_x = static_cast<int>(v->AsInt(cfg.graphics.logo.offset_x));
            if (auto* v = lg->Find("offset_y")) cfg.graphics.logo.offset_y = static_cast<int>(v->AsInt(cfg.graphics.logo.offset_y));
            if (auto* v = lg->Find("opacity")) cfg.graphics.logo.opacity = static_cast<float>(v->AsDouble(cfg.graphics.logo.opacity));
            if (auto* v = lg->Find("fade_ms")) cfg.graphics.logo.fade_ms = static_cast<int>(v->AsInt(cfg.graphics.logo.fade_ms));
        }
        if (const auto* ck = gfx->Find("clock")) {
            if (auto* v = ck->Find("enabled")) cfg.graphics.clock.enabled = v->AsBool(cfg.graphics.clock.enabled);
            if (auto* v = ck->Find("x")) cfg.graphics.clock.x = static_cast<int>(v->AsInt(cfg.graphics.clock.x));
            if (auto* v = ck->Find("y")) cfg.graphics.clock.y = static_cast<int>(v->AsInt(cfg.graphics.clock.y));
            if (auto* v = ck->Find("font_family")) cfg.graphics.clock.font_family = v->AsString(cfg.graphics.clock.font_family);
            if (auto* v = ck->Find("font_size")) cfg.graphics.clock.font_size = static_cast<int>(v->AsInt(cfg.graphics.clock.font_size));
            if (auto* v = ck->Find("bold")) cfg.graphics.clock.bold = v->AsBool(cfg.graphics.clock.bold);
            if (auto* v = ck->Find("format")) cfg.graphics.clock.format = v->AsString(cfg.graphics.clock.format);
            if (auto* v = ck->Find("text_color")) cfg.graphics.clock.text_color = v->AsString(cfg.graphics.clock.text_color);
            if (auto* v = ck->Find("box_enabled")) cfg.graphics.clock.box_enabled = v->AsBool(cfg.graphics.clock.box_enabled);
            if (auto* v = ck->Find("box_color")) cfg.graphics.clock.box_color = v->AsString(cfg.graphics.clock.box_color);
            if (auto* v = ck->Find("box_opacity")) cfg.graphics.clock.box_opacity = static_cast<float>(v->AsDouble(cfg.graphics.clock.box_opacity));
            if (auto* v = ck->Find("shadow_enabled")) cfg.graphics.clock.shadow_enabled = v->AsBool(cfg.graphics.clock.shadow_enabled);
            if (auto* v = ck->Find("opacity")) cfg.graphics.clock.opacity = static_cast<float>(v->AsDouble(cfg.graphics.clock.opacity));
            if (auto* v = ck->Find("fade_ms")) cfg.graphics.clock.fade_ms = static_cast<int>(v->AsInt(cfg.graphics.clock.fade_ms));
        }
        if (const auto* ht = gfx->Find("html")) {
            if (auto* v = ht->Find("enabled")) cfg.graphics.html.enabled = v->AsBool(cfg.graphics.html.enabled);
            if (auto* v = ht->Find("url")) cfg.graphics.html.url = v->AsString(cfg.graphics.html.url);
            if (auto* v = ht->Find("offset_x")) cfg.graphics.html.offset_x = static_cast<int>(v->AsInt(cfg.graphics.html.offset_x));
            if (auto* v = ht->Find("offset_y")) cfg.graphics.html.offset_y = static_cast<int>(v->AsInt(cfg.graphics.html.offset_y));
            if (auto* v = ht->Find("opacity")) cfg.graphics.html.opacity = static_cast<float>(v->AsDouble(cfg.graphics.html.opacity));
            if (auto* v = ht->Find("fade_ms")) cfg.graphics.html.fade_ms = static_cast<int>(v->AsInt(cfg.graphics.html.fade_ms));
        }
        if (const auto* bn = gfx->Find("banner")) {
            if (auto* v = bn->Find("enabled")) cfg.graphics.banner.enabled = v->AsBool(cfg.graphics.banner.enabled);
            if (auto* v = bn->Find("banner_directory")) cfg.graphics.banner.banner_directory = v->AsString(cfg.graphics.banner.banner_directory);
            if (auto* v = bn->Find("file_path")) cfg.graphics.banner.file_path = v->AsString(cfg.graphics.banner.file_path);
            if (auto* v = bn->Find("loop")) cfg.graphics.banner.loop = v->AsBool(cfg.graphics.banner.loop);
            if (auto* v = bn->Find("offset_x")) cfg.graphics.banner.offset_x = static_cast<int>(v->AsInt(cfg.graphics.banner.offset_x));
            if (auto* v = bn->Find("offset_y")) cfg.graphics.banner.offset_y = static_cast<int>(v->AsInt(cfg.graphics.banner.offset_y));
            if (auto* v = bn->Find("opacity")) cfg.graphics.banner.opacity = static_cast<float>(v->AsDouble(cfg.graphics.banner.opacity));
            if (auto* v = bn->Find("fade_ms")) cfg.graphics.banner.fade_ms = static_cast<int>(v->AsInt(cfg.graphics.banner.fade_ms));
        }
        if (const auto* sb = gfx->Find("subtitle")) {
            if (auto* v = sb->Find("enabled")) cfg.graphics.subtitle.enabled = v->AsBool(cfg.graphics.subtitle.enabled);
            if (auto* v = sb->Find("text")) cfg.graphics.subtitle.text = v->AsString(cfg.graphics.subtitle.text);
            if (auto* v = sb->Find("scroll_enabled")) cfg.graphics.subtitle.scroll_enabled = v->AsBool(cfg.graphics.subtitle.scroll_enabled);
            if (auto* v = sb->Find("scroll_speed")) cfg.graphics.subtitle.scroll_speed = static_cast<int>(v->AsInt(cfg.graphics.subtitle.scroll_speed));
            if (auto* v = sb->Find("y")) cfg.graphics.subtitle.y = static_cast<int>(v->AsInt(cfg.graphics.subtitle.y));
            if (auto* v = sb->Find("bar_height")) cfg.graphics.subtitle.bar_height = static_cast<int>(v->AsInt(cfg.graphics.subtitle.bar_height));
            if (auto* v = sb->Find("bg_color")) cfg.graphics.subtitle.bg_color = v->AsString(cfg.graphics.subtitle.bg_color);
            if (auto* v = sb->Find("bg_opacity")) cfg.graphics.subtitle.bg_opacity = static_cast<float>(v->AsDouble(cfg.graphics.subtitle.bg_opacity));
            if (auto* v = sb->Find("text_color")) cfg.graphics.subtitle.text_color = v->AsString(cfg.graphics.subtitle.text_color);
            if (auto* v = sb->Find("font_family")) cfg.graphics.subtitle.font_family = v->AsString(cfg.graphics.subtitle.font_family);
            if (auto* v = sb->Find("font_size")) cfg.graphics.subtitle.font_size = static_cast<int>(v->AsInt(cfg.graphics.subtitle.font_size));
            if (auto* v = sb->Find("bold")) cfg.graphics.subtitle.bold = v->AsBool(cfg.graphics.subtitle.bold);
            if (auto* v = sb->Find("opacity")) cfg.graphics.subtitle.opacity = static_cast<float>(v->AsDouble(cfg.graphics.subtitle.opacity));
            if (auto* v = sb->Find("fade_ms")) cfg.graphics.subtitle.fade_ms = static_cast<int>(v->AsInt(cfg.graphics.subtitle.fade_ms));
        }
    }

    return cfg;
}

bool EngineConfig::SaveToFile(const std::string& path, std::string* error_out) const {
    JsonValue root = JsonValue::MakeObject();

    JsonValue eng = JsonValue::MakeObject();
    eng["node_id"] = node_id;
    eng["role"] = role;
    eng["video_standard"] = format.StandardName();
    eng["audio_channels"] = format.audio_channels;
    eng["audio_sample_rate"] = format.audio_sample_rate;
    eng["clips_directory"] = clips_directory;
    eng["recordings_directory"] = recordings_directory;
    eng["state_file"] = state_file;
    eng["log_directory"] = log_directory;
    eng["log_level"] = log_level;
    root["engine"] = std::move(eng);

    JsonValue hw = JsonValue::MakeObject();
    hw["backend"] = backend;
    hw["device_index"] = device_index;
    hw["sdi_output_channel"] = sdi_output_channel;
    hw["sdi_output_mirror_channel"] = sdi_output_mirror_channel;
    hw["sdi_input_channel"] = sdi_input_channel;
    hw["sdi_input_secondary_channel"] = sdi_input_secondary_channel;
    hw["shared_card_mode"] = shared_card_mode;
    hw["card_clock_master"] = card_clock_master;
    hw["shared_live_input_shm"] = shared_live_input_shm;
    hw["reference_source"] = reference_source;
    hw["pixel_format"] = (format.pixel_format == PixelFormat::V210_10BIT) ? "V210" : "UYVY";
    hw["bypass_relay_on_shutdown"] = bypass_relay_on_shutdown;
    hw["playout_ring_frames"] = playout_ring_frames;
    hw["capture_ring_frames"] = capture_ring_frames;
    hw["preroll_frames"] = preroll_frames;
    root["hardware"] = std::move(hw);

    JsonValue ing = JsonValue::MakeObject();
    ing["profile"] = ingest_profile;
    ing["video_bitrate_bps"] = ingest_video_bitrate_bps;
    ing["gop_size"] = ingest_gop_size;
    ing["b_frames"] = ingest_b_frames;
    ing["audio_channels"] = ingest_audio_channels;
    ing["audio_bit_depth"] = ingest_audio_bit_depth;
    ing["segment_minutes"] = ingest_segment_minutes;
    ing["default_source"] = ingest_default_source;
    root["ingest"] = std::move(ing);

    JsonValue fs = JsonValue::MakeObject();
    fs["mode"] = failsafe_mode;
    fs["clip_path"] = failsafe_clip_path;
    fs["tone_enabled"] = failsafe_tone_enabled;
    fs["auto_resume_state"] = auto_resume_state;
    fs["decode_timeout_ms"] = decode_timeout_ms;
    fs["black_alarm_sec"] = black_alarm_sec;
    fs["black_autoskip_sec"] = black_autoskip_sec;
    fs["black_with_audio_autoskip_sec"] = black_with_audio_autoskip_sec;
    fs["freeze_alarm_sec"] = freeze_alarm_sec;
    fs["freeze_autoskip_sec"] = freeze_autoskip_sec;
    fs["freeze_with_audio_warn_sec"] = freeze_with_audio_warn_sec;
    fs["decode_stall_alarm_ms"] = decode_stall_alarm_ms;
    fs["decode_stall_autoskip_ms"] = decode_stall_autoskip_ms;
    fs["silence_alarm_sec"] = silence_alarm_sec;
    fs["auto_skip_on_fault"] = auto_skip_on_fault;
    root["failsafe"] = std::move(fs);

    JsonValue ipc = JsonValue::MakeObject();
    ipc["bind_address"] = ipc_bind_address;
    ipc["port"] = ipc_port;
    ipc["preview_shared_memory"] = preview_shared_memory;
    ipc["preview_width"] = preview_width;
    ipc["preview_height"] = preview_height;
    root["ipc"] = std::move(ipc);

    JsonValue gfx = JsonValue::MakeObject();
    gfx["show_on_standby"] = graphics.show_on_standby;
    {
        JsonValue lg = JsonValue::MakeObject();
        lg["enabled"] = graphics.logo.enabled;
        lg["logo_directory"] = graphics.logo.logo_directory;
        lg["file_path"] = graphics.logo.file_path;
        lg["offset_x"] = graphics.logo.offset_x;
        lg["offset_y"] = graphics.logo.offset_y;
        lg["opacity"] = static_cast<double>(graphics.logo.opacity);
        lg["fade_ms"] = graphics.logo.fade_ms;
        gfx["logo"] = std::move(lg);
    }
    {
        JsonValue ck = JsonValue::MakeObject();
        ck["enabled"] = graphics.clock.enabled;
        ck["x"] = graphics.clock.x;
        ck["y"] = graphics.clock.y;
        ck["font_family"] = graphics.clock.font_family;
        ck["font_size"] = graphics.clock.font_size;
        ck["bold"] = graphics.clock.bold;
        ck["format"] = graphics.clock.format;
        ck["text_color"] = graphics.clock.text_color;
        ck["box_enabled"] = graphics.clock.box_enabled;
        ck["box_color"] = graphics.clock.box_color;
        ck["box_opacity"] = static_cast<double>(graphics.clock.box_opacity);
        ck["shadow_enabled"] = graphics.clock.shadow_enabled;
        ck["opacity"] = static_cast<double>(graphics.clock.opacity);
        ck["fade_ms"] = graphics.clock.fade_ms;
        gfx["clock"] = std::move(ck);
    }
    {
        JsonValue ht = JsonValue::MakeObject();
        ht["enabled"] = graphics.html.enabled;
        ht["url"] = graphics.html.url;
        ht["offset_x"] = graphics.html.offset_x;
        ht["offset_y"] = graphics.html.offset_y;
        ht["opacity"] = static_cast<double>(graphics.html.opacity);
        ht["fade_ms"] = graphics.html.fade_ms;
        gfx["html"] = std::move(ht);
    }
    {
        JsonValue bn = JsonValue::MakeObject();
        bn["enabled"] = graphics.banner.enabled;
        bn["banner_directory"] = graphics.banner.banner_directory;
        bn["file_path"] = graphics.banner.file_path;
        bn["loop"] = graphics.banner.loop;
        bn["offset_x"] = graphics.banner.offset_x;
        bn["offset_y"] = graphics.banner.offset_y;
        bn["opacity"] = static_cast<double>(graphics.banner.opacity);
        bn["fade_ms"] = graphics.banner.fade_ms;
        gfx["banner"] = std::move(bn);
    }
    {
        JsonValue sb = JsonValue::MakeObject();
        sb["enabled"] = graphics.subtitle.enabled;
        sb["text"] = graphics.subtitle.text;
        sb["scroll_enabled"] = graphics.subtitle.scroll_enabled;
        sb["scroll_speed"] = graphics.subtitle.scroll_speed;
        sb["y"] = graphics.subtitle.y;
        sb["bar_height"] = graphics.subtitle.bar_height;
        sb["bg_color"] = graphics.subtitle.bg_color;
        sb["bg_opacity"] = static_cast<double>(graphics.subtitle.bg_opacity);
        sb["text_color"] = graphics.subtitle.text_color;
        sb["font_family"] = graphics.subtitle.font_family;
        sb["font_size"] = graphics.subtitle.font_size;
        sb["bold"] = graphics.subtitle.bold;
        sb["opacity"] = static_cast<double>(graphics.subtitle.opacity);
        sb["fade_ms"] = graphics.subtitle.fade_ms;
        gfx["subtitle"] = std::move(sb);
    }
    root["graphics"] = std::move(gfx);

    std::ofstream ofs(path, std::ios::out | std::ios::trunc);
    if (!ofs.is_open()) {
        if (error_out) *error_out = "Could not write config file: " + path;
        return false;
    }
    ofs << root.Dump(true) << "\n";
    ofs.flush();
    return ofs.good();
}

} // namespace broadcast
