#include "broadcast/ipc/control_server.hpp"
#include "broadcast/core/logger.hpp"
#include "broadcast/media/mxf_probe.hpp"
#include "broadcast/service/engine_runner.hpp"

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#endif

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <filesystem>

namespace broadcast {

namespace {

std::string CurrentLocalTimeStr() {
    std::time_t now = std::time(nullptr);
    std::tm tm_buf{};
#ifdef _WIN32
    localtime_s(&tm_buf, &now);
#else
    localtime_r(&now, &tm_buf);
#endif
    char buf[32];
    std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d",
                  tm_buf.tm_year + 1900, tm_buf.tm_mon + 1, tm_buf.tm_mday,
                  tm_buf.tm_hour, tm_buf.tm_min, tm_buf.tm_sec);
    return std::string(buf);
}

std::string ToLowerAscii(std::string s) {
    for (char& c : s) {
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    }
    return s;
}

std::filesystem::path Utf8ToPath(const std::string& utf8) {
    return std::filesystem::u8path(utf8);
}

std::string PathToUtf8(const std::filesystem::path& p) {
    auto u8 = p.u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}

void QueryDiskSpace(const std::string& dir, uint64_t& free_bytes, uint64_t& total_bytes) {
    free_bytes = 0;
    total_bytes = 0;
    std::error_code ec;
    auto sp = std::filesystem::space(Utf8ToPath(dir), ec);
    if (!ec) {
        free_bytes = static_cast<uint64_t>(sp.available);
        total_bytes = static_cast<uint64_t>(sp.capacity);
    }
}

bool ResolveSafeClipPath(const std::string& clips_dir, const std::string& name_or_path,
                         std::filesystem::path& out_path, std::string& err) {
    if (name_or_path.empty()) {
        err = "file_name or path is required";
        return false;
    }
    // Reject obvious path traversal attempts before normalization
    if (name_or_path.find("..") != std::string::npos) {
        err = "Path traversal ('..') is not allowed";
        return false;
    }

    std::filesystem::path root = Utf8ToPath(clips_dir).lexically_normal();
    std::filesystem::path req = Utf8ToPath(name_or_path);
    std::filesystem::path candidate = req.is_absolute()
        ? req.lexically_normal()
        : (root / req).lexically_normal();

    std::string root_low = ToLowerAscii(PathToUtf8(root));
    while (!root_low.empty() && (root_low.back() == '\\' || root_low.back() == '/')) {
        root_low.pop_back();
    }
    std::string cand_low = ToLowerAscii(PathToUtf8(candidate));
    if (cand_low.size() <= root_low.size() ||
        cand_low.compare(0, root_low.size(), root_low) != 0 ||
        (cand_low[root_low.size()] != '\\' && cand_low[root_low.size()] != '/')) {
        err = "Requested path is outside clips_directory";
        return false;
    }

    out_path = candidate;
    return true;
}

void CheckPlaylistUsage(const std::vector<PlaylistItem>& items, const std::string& file_name_lower,
                        bool& in_use_on_air, bool& in_use_cued) {
    in_use_on_air = false;
    in_use_cued = false;
    for (const auto& it : items) {
        if (it.type != PlaylistItemType::Clip || it.file_path.empty()) continue;
        std::string item_fn = ToLowerAscii(PathToUtf8(Utf8ToPath(it.file_path).filename()));
        if (item_fn == file_name_lower) {
            if (it.state == PlaylistItemState::OnAir) in_use_on_air = true;
            if (it.state == PlaylistItemState::Cued) in_use_cued = true;
        }
    }
}

bool SendAll(SOCKET s, const char* data, size_t len) {
    size_t sent = 0;
    while (sent < len) {
        int n = send(s, data + sent, static_cast<int>(len - sent), 0);
        if (n <= 0) return false;
        sent += static_cast<size_t>(n);
    }
    return true;
}

bool RecvAll(SOCKET s, char* data, size_t len) {
    size_t got = 0;
    while (got < len) {
        int n = recv(s, data + got, static_cast<int>(len - got), 0);
        if (n <= 0) return false;
        got += static_cast<size_t>(n);
    }
    return true;
}

const char* TransportStateToString(TransportState st) {
    switch (st) {
        case TransportState::Stopped: return "STOPPED";
        case TransportState::Cued:    return "CUED";
        case TransportState::Playing: return "PLAYING";
        case TransportState::Paused:  return "PAUSED";
    }
    return "STOPPED";
}

const char* FrameSourceToString(FrameSource src) {
    switch (src) {
        case FrameSource::Black:         return "BLACK";
        case FrameSource::FileClip:      return "FILE_CLIP";
        case FrameSource::LiveSdi:       return "LIVE_SDI";
        case FrameSource::FailsafeBars:  return "FAILSAFE_BARS";
        case FrameSource::FailsafeSlate: return "FAILSAFE_SLATE";
    }
    return "BLACK";
}

const char* ItemStateToString(PlaylistItemState st) {
    switch (st) {
        case PlaylistItemState::Ready: return "READY";
        case PlaylistItemState::Cued:  return "CUED";
        case PlaylistItemState::OnAir: return "ON_AIR";
        case PlaylistItemState::Done:  return "DONE";
        case PlaylistItemState::Error: return "ERROR";
    }
    return "READY";
}

} // namespace

ControlServer::ControlServer(PlaylistEngine& engine, IVideoIOBackend& hardware,
                             MediaLibrary* media_library, PreviewShmPublisher* preview,
                             EngineRunner* runner)
    : engine_(engine), hardware_(hardware), media_library_(media_library),
      preview_(preview), runner_(runner) {}

ControlServer::~ControlServer() {
    Stop();
}

bool ControlServer::Start(const std::string& bind_address, int port) {
    Stop();
    bind_address_ = bind_address;
    port_ = port;

#ifdef _WIN32
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        BC_LOG_ERROR("ControlServer", "WSAStartup failed.");
        return false;
    }

    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) {
        BC_LOG_ERROR("ControlServer", "Failed to create listen socket.");
        return false;
    }

    BOOL excl = TRUE;
    setsockopt(s, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, reinterpret_cast<const char*>(&excl), sizeof(excl));

    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(static_cast<u_short>(port_));
    if (bind_address_.empty() || bind_address_ == "0.0.0.0") {
        addr.sin_addr.s_addr = INADDR_ANY;
    } else {
        inet_pton(AF_INET, bind_address_.c_str(), &addr.sin_addr);
    }

    if (bind(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == SOCKET_ERROR) {
        closesocket(s);
        BC_LOG_ERROR("ControlServer", "Bind failed on " + bind_address_ + ":" + std::to_string(port_));
        return false;
    }

    if (listen(s, SOMAXCONN) == SOCKET_ERROR) {
        closesocket(s);
        BC_LOG_ERROR("ControlServer", "Listen failed.");
        return false;
    }

    listen_socket_ = static_cast<uintptr_t>(s);
#endif

    running_.store(true, std::memory_order_release);
    accept_thread_ = std::thread(&ControlServer::AcceptLoop, this);
    BC_LOG_INFO("ControlServer", "Listening on tcp://" + bind_address_ + ":" + std::to_string(port_));
    return true;
}

void ControlServer::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel)) return;
#ifdef _WIN32
    if (listen_socket_ != ~static_cast<uintptr_t>(0)) {
        closesocket(static_cast<SOCKET>(listen_socket_));
        listen_socket_ = ~static_cast<uintptr_t>(0);
    }
    {
        std::lock_guard<std::mutex> lk(sessions_mu_);
        for (auto& kv : sessions_) {
            if (kv.second.socket != ~static_cast<uintptr_t>(0)) {
                shutdown(static_cast<SOCKET>(kv.second.socket), SD_BOTH);
                closesocket(static_cast<SOCKET>(kv.second.socket));
            }
        }
    }
#endif
    if (accept_thread_.joinable()) {
        accept_thread_.join();
    }
    BC_LOG_INFO("ControlServer", "Stopped.");
}

void ControlServer::AcceptLoop() {
#ifdef _WIN32
    while (running_.load(std::memory_order_acquire)) {
        SOCKET ls = static_cast<SOCKET>(listen_socket_);
        sockaddr_in cli_addr{};
        int cli_len = sizeof(cli_addr);
        SOCKET cs = accept(ls, reinterpret_cast<sockaddr*>(&cli_addr), &cli_len);
        if (cs == INVALID_SOCKET) {
            if (!running_.load(std::memory_order_acquire)) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
            continue;
        }
        BOOL nodelay = TRUE;
        setsockopt(cs, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&nodelay), sizeof(nodelay));

        char ip_buf[INET_ADDRSTRLEN] = {};
        inet_ntop(AF_INET, &cli_addr.sin_addr, ip_buf, sizeof(ip_buf));
        uint16_t cli_port = ntohs(cli_addr.sin_port);
        uint64_t sid = next_session_id_.fetch_add(1, std::memory_order_relaxed);
        {
            std::lock_guard<std::mutex> lk(sessions_mu_);
            ClientSession sess;
            sess.id = sid;
            sess.socket = static_cast<uintptr_t>(cs);
            sess.remote_ip = ip_buf;
            sess.remote_port = cli_port;
            sess.connected_at = CurrentLocalTimeStr();
            sess.last_method = "connected";
            sess.client_name = "TCP Client";
            sessions_[sid] = std::move(sess);
        }
        BC_LOG_INFO("ControlServer", "Client #" + std::to_string(sid) + " connected from " +
                    std::string(ip_buf) + ":" + std::to_string(cli_port));
        std::thread(&ControlServer::HandleClient, this, static_cast<uintptr_t>(cs), sid).detach();
    }
#endif
}

bool ControlServer::IsAllowedWhileLocked(const std::string& method) {
    return method == "system.ping" ||
           method == "system.hello" ||
           method == "system.get_status" ||
           method == "system.get_logs" ||
           method == "system.get_engine_config" ||
           method == "system.save_engine_config" ||
           method == "system.get_sessions" ||
           method == "system.disconnect_client" ||
           method == "system.set_control_lock" ||
           method == "playlist.get" ||
           method == "media.list" ||
           method == "media.probe" ||
           method == "graphics.get" ||
           method == "graphics.list_logos" ||
           method == "graphics.list_banners" ||
           method == "ingest.get_status";
}

void ControlServer::HandleClient(uintptr_t client_socket, uint64_t session_id) {
#ifdef _WIN32
    SOCKET cs = static_cast<SOCKET>(client_socket);
    constexpr uint32_t kMaxMsg = 4u * 1024u * 1024u;

    while (running_.load(std::memory_order_acquire)) {
        uint8_t hdr[4];
        if (!RecvAll(cs, reinterpret_cast<char*>(hdr), 4)) break;
        uint32_t len = (static_cast<uint32_t>(hdr[0]) << 24) |
                       (static_cast<uint32_t>(hdr[1]) << 16) |
                       (static_cast<uint32_t>(hdr[2]) << 8) |
                       static_cast<uint32_t>(hdr[3]);
        if (len == 0 || len > kMaxMsg) break;

        std::string payload(len, '\0');
        if (!RecvAll(cs, payload.data(), len)) break;

        JsonValue req;
        JsonValue resp = JsonValue::MakeObject();
        std::string parse_err;
        if (!JsonValue::Parse(payload, req, &parse_err) || !req.IsObject()) {
            resp["id"] = 0;
            resp["ok"] = false;
            resp["error"] = "Invalid JSON: " + parse_err;
        } else {
            int64_t id = req.Find("id") ? req.Find("id")->AsInt(0) : 0;
            std::string method = req.Find("method") ? req.Find("method")->AsString("") : "";
            JsonValue params = req.Find("params") ? *req.Find("params") : JsonValue::MakeObject();

            {
                std::lock_guard<std::mutex> lk(sessions_mu_);
                auto it = sessions_.find(session_id);
                if (it != sessions_.end()) {
                    it->second.last_method = method;
                    it->second.command_count++;
                    if (method == "audio.subscribe") {
                        it->second.is_audio_stream = true;
                        if (it->second.client_name == "TCP Client") {
                            it->second.client_name = "Audio Monitor";
                        }
                    } else if (method == "playlist.get" || method == "transport.play" || method == "transport.next") {
                        if (it->second.client_name == "TCP Client") {
                            it->second.client_name = "BroadcastControlUI";
                        }
                    }
                }
            }

            // Continuous low-latency 48kHz Stereo PCM audio monitor stream on same TCP port (9550)
            if (method == "audio.subscribe") {
                std::string src = params.Find("source") ? params.Find("source")->AsString("program") : "program";
                bool is_sdi = (src == "sdi_in");
                JsonValue ack = JsonValue::MakeObject();
                ack["id"] = id;
                ack["ok"] = (preview_ != nullptr);
                JsonValue res = JsonValue::MakeObject();
                res["sample_rate"] = 48000;
                res["channels"] = 2;
                res["bits"] = 16;
                res["source"] = is_sdi ? "sdi_in" : "program";
                ack["result"] = std::move(res);
                ack["error"] = preview_ ? "" : "Preview audio monitor unavailable";

                std::string ack_str = ack.Dump(false);
                uint32_t ack_len = static_cast<uint32_t>(ack_str.size());
                uint8_t ack_hdr[4] = {
                    static_cast<uint8_t>((ack_len >> 24) & 0xFF),
                    static_cast<uint8_t>((ack_len >> 16) & 0xFF),
                    static_cast<uint8_t>((ack_len >> 8) & 0xFF),
                    static_cast<uint8_t>(ack_len & 0xFF)
                };
                if (!SendAll(cs, reinterpret_cast<const char*>(ack_hdr), 4) ||
                    !SendAll(cs, ack_str.data(), ack_str.size()) || !preview_) {
                    break;
                }

                uint64_t last_seq = 0;
                std::vector<int16_t> pcm;
                while (running_.load(std::memory_order_acquire)) {
                    if (!preview_->WaitForNextAudioChunk(is_sdi, last_seq, pcm, running_)) break;
                    if (pcm.empty()) continue;
                    uint32_t byte_len = static_cast<uint32_t>(pcm.size() * sizeof(int16_t));
                    uint8_t ch_hdr[4] = {
                        static_cast<uint8_t>((byte_len >> 24) & 0xFF),
                        static_cast<uint8_t>((byte_len >> 16) & 0xFF),
                        static_cast<uint8_t>((byte_len >> 8) & 0xFF),
                        static_cast<uint8_t>(byte_len & 0xFF)
                    };
                    if (!SendAll(cs, reinterpret_cast<const char*>(ch_hdr), 4) ||
                        !SendAll(cs, reinterpret_cast<const char*>(pcm.data()), byte_len)) {
                        break;
                    }
                }
                break;
            }

            bool ok = true;
            std::string err;
            JsonValue result = DispatchRequest(method, params, session_id, ok, err);
            resp["id"] = id;
            resp["ok"] = ok;
            resp["result"] = std::move(result);
            resp["error"] = err;
        }

        std::string out_str = resp.Dump(false);
        uint32_t out_len = static_cast<uint32_t>(out_str.size());
        uint8_t out_hdr[4] = {
            static_cast<uint8_t>((out_len >> 24) & 0xFF),
            static_cast<uint8_t>((out_len >> 16) & 0xFF),
            static_cast<uint8_t>((out_len >> 8) & 0xFF),
            static_cast<uint8_t>(out_len & 0xFF)
        };
        if (!SendAll(cs, reinterpret_cast<const char*>(out_hdr), 4) ||
            !SendAll(cs, out_str.data(), out_str.size())) {
            break;
        }
    }

    {
        std::string peer_desc;
        {
            std::lock_guard<std::mutex> lk(sessions_mu_);
            auto it = sessions_.find(session_id);
            if (it != sessions_.end()) {
                peer_desc = it->second.remote_ip + ":" + std::to_string(it->second.remote_port);
                sessions_.erase(it);
            }
        }
        if (!peer_desc.empty()) {
            BC_LOG_INFO("ControlServer", "Client #" + std::to_string(session_id) + " disconnected (" + peer_desc + ")");
        }
    }
    closesocket(cs);
#else
    (void)client_socket;
    (void)session_id;
#endif
}

JsonValue ControlServer::DispatchRequest(const std::string& method, const JsonValue& params,
                                         uint64_t session_id, bool& ok, std::string& err) {
    ok = true;
    err.clear();

    if (control_locked_.load(std::memory_order_acquire) && !IsAllowedWhileLocked(method)) {
        ok = false;
        err = "Engine kontrol kilidi aktif (Engine Manager tarafindan kilitlendi)";
        return JsonValue::MakeObject();
    }

    if (method == "system.hello") {
        std::string cname = params.Find("client_name") ? params.Find("client_name")->AsString("") : "";
        if (!cname.empty()) {
            std::lock_guard<std::mutex> lk(sessions_mu_);
            auto it = sessions_.find(session_id);
            if (it != sessions_.end()) {
                it->second.client_name = cname;
            }
        }
        JsonValue res = JsonValue::MakeObject();
        res["session_id"] = static_cast<int64_t>(session_id);
        res["node_id"] = engine_.Config().node_id;
        res["control_locked"] = control_locked_.load(std::memory_order_acquire);
        return res;
    }

    if (method == "system.get_sessions") {
        JsonValue arr = JsonValue::MakeArray();
        {
            std::lock_guard<std::mutex> lk(sessions_mu_);
            for (const auto& kv : sessions_) {
                const auto& s = kv.second;
                JsonValue o = JsonValue::MakeObject();
                o["id"] = static_cast<int64_t>(s.id);
                o["remote_ip"] = s.remote_ip;
                o["remote_port"] = static_cast<int64_t>(s.remote_port);
                o["connected_at"] = s.connected_at;
                o["last_method"] = s.last_method;
                o["client_name"] = s.client_name;
                o["command_count"] = static_cast<int64_t>(s.command_count);
                o["is_audio_stream"] = s.is_audio_stream;
                o["is_self"] = (s.id == session_id);
                arr.PushBack(std::move(o));
            }
        }
        JsonValue res = JsonValue::MakeObject();
        res["control_locked"] = control_locked_.load(std::memory_order_acquire);
        res["self_session_id"] = static_cast<int64_t>(session_id);
        res["bind_address"] = bind_address_;
        res["port"] = static_cast<int64_t>(port_);
        res["sessions"] = std::move(arr);
        return res;
    }

    if (method == "system.disconnect_client") {
        bool all_others = params.Find("disconnect_all_others") ? params.Find("disconnect_all_others")->AsBool(false) : false;
        int64_t target_id = params.Find("client_id") ? params.Find("client_id")->AsInt(0) : 0;
        int disconnected = 0;
        std::vector<std::pair<uint64_t, uintptr_t>> to_close;
        {
            std::lock_guard<std::mutex> lk(sessions_mu_);
            for (const auto& kv : sessions_) {
                if (all_others) {
                    if (kv.first != session_id) {
                        to_close.emplace_back(kv.first, kv.second.socket);
                    }
                } else if (target_id > 0 && kv.first == static_cast<uint64_t>(target_id)) {
                    to_close.emplace_back(kv.first, kv.second.socket);
                }
            }
        }
#ifdef _WIN32
        for (const auto& item : to_close) {
            if (item.second != ~static_cast<uintptr_t>(0)) {
                shutdown(static_cast<SOCKET>(item.second), SD_BOTH);
                closesocket(static_cast<SOCKET>(item.second));
                disconnected++;
                BC_LOG_WARN("ControlServer", "Operator disconnected client #" + std::to_string(item.first));
            }
        }
#endif
        JsonValue res = JsonValue::MakeObject();
        res["disconnected_count"] = disconnected;
        return res;
    }

    if (method == "system.set_control_lock") {
        bool locked = params.Find("locked") ? params.Find("locked")->AsBool(false) : false;
        control_locked_.store(locked, std::memory_order_release);
        BC_LOG_WARN("ControlServer", std::string("Engine control lock ") + (locked ? "ENABLED" : "DISABLED") +
                    " by session #" + std::to_string(session_id));
        JsonValue res = JsonValue::MakeObject();
        res["control_locked"] = locked;
        return res;
    }

    if (method == "system.ping") {
        JsonValue res = JsonValue::MakeObject();
        res["pong"] = true;
        res["node_id"] = engine_.Config().node_id;
        return res;
    }

    if (method == "system.get_status") {
        EngineTelemetry t = engine_.GetTelemetry();
        HardwareStatus h = runner_ ? runner_->GetHardwareStatus() : hardware_.GetStatus();
        SystemResourceSnapshot sys = runner_ ? runner_->GetSystemMetrics() : SystemResourceSnapshot{};
        EngineConfig active_cfg = runner_ ? runner_->GetActiveConfig() : engine_.Config();

        JsonValue res = JsonValue::MakeObject();
        res["node_id"] = t.node_id;
        res["role"] = t.role;
        res["video_standard"] = t.video_standard;
        res["clips_directory"] = active_cfg.clips_directory;
        res["recordings_directory"] = active_cfg.recordings_directory;
        res["preview_shm"] = active_cfg.preview_shared_memory;
        res["telemetry_csv_path"] = runner_ ? runner_->GetTelemetryCsvPath() : "";

        res["transport_state"] = TransportStateToString(t.transport_state);
        res["hold_state"] = t.hold_state;
        res["live_override"] = t.live_override;
        res["emergency_slate"] = t.emergency_slate;
        res["control_locked"] = control_locked_.load(std::memory_order_acquire);
        {
            std::lock_guard<std::mutex> lk(sessions_mu_);
            res["connected_clients"] = static_cast<int64_t>(sessions_.size());
        }
        res["active_source"] = FrameSourceToString(t.active_source);
        res["active_item_id"] = t.active_item_id;
        res["active_item_title"] = t.active_item_title;
        res["cued_item_id"] = t.cued_item_id;
        res["cued_item_title"] = t.cued_item_title;

        res["clip_current_frame"] = t.clip_current_frame;
        res["clip_total_frames"] = t.clip_total_frames;
        res["clip_remaining_frames"] = t.clip_remaining_frames;
        res["clip_remaining_tc"] = Timecode::FromFrameCount(t.clip_remaining_frames, 25).ToString();
        res["program_tc"] = t.program_tc.ToString();
        res["sdi_in_tc"] = t.sdi_in_tc.ToString();

        res["total_program_frames"] = t.total_program_frames;
        res["total_capture_frames"] = t.total_capture_frames;
        res["underrun_frames"] = t.underrun_frames;
        res["gapless_switches"] = t.gapless_switches;
        res["audio_shortfall_frames"] = t.audio_shortfall_frames;
        res["audio_silence_frames"] = t.audio_silence_frames;
        res["audio_clip_frames"] = t.audio_clip_frames;
        res["frame_pool_overflows"] = t.frame_pool_overflows;
        res["avg_decode_ms"] = t.avg_decode_ms;
        res["max_decode_ms"] = t.max_decode_ms;

        res["playout_buffer_depth"] = static_cast<int64_t>(t.playout_buffer_depth);
        res["playout_buffer_capacity"] = static_cast<int64_t>(t.playout_buffer_capacity);
        res["capture_buffer_depth"] = static_cast<int64_t>(t.capture_buffer_depth);
        res["frame_pool_in_use"] = static_cast<int64_t>(t.frame_pool_in_use);
        res["frame_pool_capacity"] = static_cast<int64_t>(t.frame_pool_capacity);

        res["black_alarm_active"] = t.black_alarm_active;
        res["black_screen_sec"] = t.black_screen_sec;
        res["freeze_alarm_active"] = t.freeze_alarm_active;
        res["freeze_frame_sec"] = t.freeze_frame_sec;
        res["decode_stall_alarm_active"] = t.decode_stall_alarm_active;
        res["decode_stall_sec"] = t.decode_stall_sec;
        res["silence_alarm_active"] = t.silence_alarm_active;
        res["audio_silence_sec"] = t.audio_silence_sec;
        res["failsafe_loop_active"] = t.failsafe_loop_active;
        res["failsafe_clip_path"] = t.failsafe_clip_path;
        res["auto_skip_count"] = t.auto_skip_count;
        res["active_alarm_code"] = t.active_alarm_code;
        res["active_alarm_message"] = t.active_alarm_message;

        JsonValue pvu = JsonValue::MakeArray();
        JsonValue ivu = JsonValue::MakeArray();
        for (int i = 0; i < 8; ++i) {
            pvu.PushBack(static_cast<double>(t.program_vu_dbfs[i]));
            ivu.PushBack(static_cast<double>(t.sdi_in_vu_dbfs[i]));
        }
        res["program_vu_dbfs"] = std::move(pvu);
        res["sdi_in_vu_dbfs"] = std::move(ivu);

        JsonValue sys_obj = JsonValue::MakeObject();
        sys_obj["process_cpu_percent"] = sys.process_cpu_percent;
        sys_obj["system_cpu_percent"] = sys.system_cpu_percent;
        sys_obj["process_ram_mb"] = sys.process_ram_mb;
        sys_obj["process_private_mb"] = sys.process_private_mb;
        sys_obj["system_ram_used_mb"] = sys.system_ram_used_mb;
        sys_obj["system_ram_total_mb"] = sys.system_ram_total_mb;
        sys_obj["uptime_seconds"] = sys.uptime_seconds;

        uint64_t clips_disk_free = 0, clips_disk_total = 0;
        QueryDiskSpace(active_cfg.clips_directory, clips_disk_free, clips_disk_total);
        sys_obj["clips_disk_free_bytes"] = clips_disk_free;
        sys_obj["clips_disk_total_bytes"] = clips_disk_total;
        sys_obj["clips_disk_free_gb"] = static_cast<double>(clips_disk_free) / (1024.0 * 1024.0 * 1024.0);
        res["system"] = std::move(sys_obj);

        JsonValue hw = JsonValue::MakeObject();
        hw["backend_name"] = h.backend_name;
        hw["device_name"] = h.device_name;
        hw["running"] = h.running;
        hw["genlock_locked"] = h.genlock_locked;
        hw["reference_source_active"] = h.reference_source_active;
        hw["reference_format"] = h.reference_format;
        hw["reference_rate_match"] = h.reference_rate_match;
        hw["genlock_unlock_events"] = h.genlock_unlock_events;
        hw["sdi_input_locked"] = h.sdi_input_locked;
        hw["sdi_input_format"] = h.sdi_input_format;
        hw["bypass_relay_engaged"] = h.bypass_relay_engaged;
        hw["output_frames"] = h.output_frames;
        hw["output_dropped_frames"] = h.output_dropped_frames;
        hw["output_bad_xfers"] = h.output_bad_xfers;
        hw["input_frames"] = h.input_frames;
        hw["input_dropped_frames"] = h.input_dropped_frames;
        hw["avg_frame_jitter_ms"] = h.avg_frame_jitter_ms;
        hw["max_frame_jitter_ms"] = h.max_frame_jitter_ms;
        hw["temperature_c"] = h.temperature_c;
        JsonValue ports_arr = JsonValue::MakeArray();
        for (const auto& p : h.sdi_ports) {
            JsonValue po = JsonValue::MakeObject();
            po["port_number"] = p.port_number;
            po["direction"] = p.direction;
            po["role"] = p.role;
            po["signal_format"] = p.signal_format;
            po["locked"] = p.locked;
            ports_arr.PushBack(std::move(po));
        }
        hw["sdi_ports"] = std::move(ports_arr);
        res["hardware"] = std::move(hw);

        JsonValue ing = JsonValue::MakeObject();
        ing["active"] = t.ingest.active;
        ing["source_name"] = t.ingest.source_name;
        ing["current_file"] = t.ingest.current_file;
        ing["frames_written"] = t.ingest.frames_written;
        ing["frames_dropped"] = t.ingest.frames_dropped;
        ing["segments_completed"] = static_cast<int64_t>(t.ingest.segments_completed);
        ing["queue_depth"] = static_cast<int64_t>(t.ingest.queue_depth);
        ing["duration_tc"] = Timecode::FromFrameCount(static_cast<int64_t>(t.ingest.frames_written), 25).ToString();
        res["ingest"] = std::move(ing);

        if (runner_ && runner_->GetCompositor()) {
            GraphicsStatus gs = runner_->GetCompositor()->GetStatus();
            JsonValue gfx = JsonValue::MakeObject();
            gfx["logo_enabled"] = gs.logo_enabled;
            gfx["logo_file"] = gs.logo_file;
            gfx["logo_loaded"] = gs.logo_loaded;
            gfx["logo_loading"] = gs.logo_loading;
            gfx["logo_error"] = gs.logo_error;
            gfx["clock_enabled"] = gs.clock_enabled;
            gfx["html_enabled"] = gs.html_enabled;
            gfx["html_ready"] = gs.html_ready;
            gfx["html_status"] = gs.html_status;
            gfx["banner_enabled"] = gs.banner_enabled;
            gfx["banner_file"] = gs.banner_file;
            gfx["banner_playing"] = gs.banner_playing;
            gfx["banner_frame_index"] = gs.banner_frame_index;
            gfx["banner_total_frames"] = gs.banner_total_frames;
            gfx["banner_error"] = gs.banner_error;
            gfx["subtitle_enabled"] = gs.subtitle_enabled;
            gfx["subtitle_text"] = gs.subtitle_text;
            gfx["composite_ms"] = gs.last_composite_ms;
            res["graphics"] = std::move(gfx);
        }

        return res;
    }

    if (method == "system.get_logs") {
        size_t limit = params.Find("limit") ? static_cast<size_t>(params.Find("limit")->AsInt(250)) : 250;
        std::string cat_filter = params.Find("category") ? params.Find("category")->AsString("") : "";
        std::string min_lvl_str = params.Find("min_level") ? params.Find("min_level")->AsString("") : "";
        LogLevel min_lvl = min_lvl_str.empty() ? LogLevel::Trace : Logger::LevelFromString(min_lvl_str);

        auto entries = Logger::Instance().GetRecentEntries(limit, cat_filter, min_lvl);
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& e : entries) {
            JsonValue o = JsonValue::MakeObject();
            o["timestamp"] = e.timestamp;
            o["level"] = Logger::LevelToString(e.level);
            o["category"] = Logger::CategoryToString(e.category);
            o["component"] = e.component;
            o["message"] = e.message;
            arr.PushBack(std::move(o));
        }
        JsonValue res = JsonValue::MakeObject();
        res["entries"] = std::move(arr);
        res["alarm_count"] = static_cast<int64_t>(Logger::Instance().GetAlarmCount());
        res["log_day_dir"] = Logger::Instance().GetCurrentDayDir();
        return res;
    }

    if (method == "clips.list") {
        bool mxf_only = params.Find("mxf_only") ? params.Find("mxf_only")->AsBool(true) : true;
        bool rescan = params.Find("rescan") ? params.Find("rescan")->AsBool(false) : false;
        std::vector<ClipMetadata> clips;
        bool indexing = false;
        if (media_library_) {
            if (rescan) media_library_->TriggerRescan();
            clips = media_library_->GetClipsSnapshot(mxf_only);
            indexing = media_library_->IsIndexing();
        } else {
            clips = MxfProbe::ScanDirectory(engine_.Config().clips_directory, mxf_only);
        }
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& c : clips) {
            JsonValue o = JsonValue::MakeObject();
            o["file_path"] = c.file_path;
            o["file_name"] = c.file_name;
            o["file_size_bytes"] = c.file_size_bytes;
            o["container_format"] = c.container_format;
            o["video_codec"] = c.video_codec;
            o["width"] = c.width;
            o["height"] = c.height;
            o["fps_num"] = c.fps_num;
            o["fps_den"] = c.fps_den;
            o["interlaced"] = c.interlaced;
            o["audio_streams"] = c.audio_streams;
            o["total_audio_channels"] = c.total_audio_channels;
            o["audio_sample_rate"] = c.audio_sample_rate;
            o["duration_frames"] = c.duration_frames;
            o["duration_tc"] = Timecode::FromFrameCount(c.duration_frames, 25).ToString();
            o["start_tc"] = c.start_timecode.ToString();
            o["broadcast_compliant"] = c.broadcast_compliant;
            o["compliance_note"] = c.compliance_note;
            o["valid"] = c.valid;
            o["error"] = c.error;
            arr.PushBack(std::move(o));
        }
        JsonValue res = JsonValue::MakeObject();
        res["directory"] = engine_.Config().clips_directory;
        res["indexing"] = indexing;
        res["total_clips"] = static_cast<int64_t>(clips.size());
        res["clips"] = std::move(arr);
        return res;
    }

    if (method == "clips.probe_file") {
        EngineConfig active_cfg = runner_ ? runner_->GetActiveConfig() : engine_.Config();
        std::string req_name = params.Find("file_name") ? params.Find("file_name")->AsString("") : "";
        if (req_name.empty() && params.Find("path")) {
            req_name = params.Find("path")->AsString("");
        }
        bool do_probe = params.Find("probe") ? params.Find("probe")->AsBool(true) : true;
        bool rescan_lib = params.Find("rescan_library") ? params.Find("rescan_library")->AsBool(false) : false;

        std::filesystem::path resolved;
        if (!ResolveSafeClipPath(active_cfg.clips_directory, req_name, resolved, err)) {
            ok = false;
            return JsonValue::MakeObject();
        }

        std::string resolved_utf8 = PathToUtf8(resolved);
        std::string file_name = PathToUtf8(resolved.filename());
        std::string file_name_low = ToLowerAscii(file_name);

        auto pl_items = engine_.GetPlaylist();
        bool in_use_on_air = false;
        bool in_use_cued = false;
        CheckPlaylistUsage(pl_items, file_name_low, in_use_on_air, in_use_cued);

        uint64_t disk_free = 0, disk_total = 0;
        QueryDiskSpace(active_cfg.clips_directory, disk_free, disk_total);

        std::error_code ec;
        bool exists = std::filesystem::exists(resolved, ec) && std::filesystem::is_regular_file(resolved, ec);
        uint64_t fsize = exists ? static_cast<uint64_t>(std::filesystem::file_size(resolved, ec)) : 0;

        JsonValue res = JsonValue::MakeObject();
        res["file_path"] = resolved_utf8;
        res["file_name"] = file_name;
        res["exists"] = exists;
        res["file_size_bytes"] = fsize;
        res["in_use_on_air"] = in_use_on_air;
        res["in_use_cued"] = in_use_cued;
        res["safe_to_overwrite"] = (!in_use_on_air && !in_use_cued);
        res["clips_disk_free_bytes"] = disk_free;
        res["clips_disk_total_bytes"] = disk_total;
        res["clips_disk_free_gb"] = static_cast<double>(disk_free) / (1024.0 * 1024.0 * 1024.0);

        if (exists && do_probe) {
            ClipMetadata meta = MxfProbe::ProbeFile(resolved_utf8);
            res["valid"] = meta.valid;
            res["broadcast_compliant"] = meta.broadcast_compliant;
            res["compliance_note"] = meta.compliance_note;
            res["error"] = meta.error;
            res["container_format"] = meta.container_format;
            res["video_codec"] = meta.video_codec;
            res["width"] = meta.width;
            res["height"] = meta.height;
            res["fps_num"] = meta.fps_num;
            res["fps_den"] = meta.fps_den;
            res["interlaced"] = meta.interlaced;
            res["audio_streams"] = meta.audio_streams;
            res["total_audio_channels"] = meta.total_audio_channels;
            res["audio_sample_rate"] = meta.audio_sample_rate;
            res["duration_frames"] = meta.duration_frames;
            res["duration_seconds"] = meta.duration_seconds;
            res["duration_tc"] = Timecode::FromFrameCount(meta.duration_frames, 25).ToString();
            res["start_tc"] = meta.start_timecode.ToString();

            if (rescan_lib && meta.valid) {
                if (media_library_) media_library_->TriggerRescan();
                engine_.VerifyPlaylistFiles();
            }
        } else {
            res["valid"] = false;
            res["broadcast_compliant"] = false;
            res["compliance_note"] = "";
            res["error"] = exists ? "" : "File not found";
            res["duration_frames"] = static_cast<int64_t>(0);
            res["duration_tc"] = "00:00:00:00";
        }
        return res;
    }

    if (method == "clips.check_batch") {
        EngineConfig active_cfg = runner_ ? runner_->GetActiveConfig() : engine_.Config();
        const JsonValue* names_arr = params.Find("file_names");
        if (!names_arr || !names_arr->IsArray()) {
            ok = false;
            err = "file_names array is required";
            return JsonValue::MakeObject();
        }
        bool probe_existing = params.Find("probe_existing") ? params.Find("probe_existing")->AsBool(false) : false;

        auto pl_items = engine_.GetPlaylist();
        uint64_t disk_free = 0, disk_total = 0;
        QueryDiskSpace(active_cfg.clips_directory, disk_free, disk_total);

        JsonValue out_files = JsonValue::MakeArray();
        int64_t existing_count = 0;
        int64_t missing_count = 0;

        for (const auto& entry : names_arr->AsArray()) {
            std::string req_name = entry.AsString("");
            JsonValue fo = JsonValue::MakeObject();
            std::filesystem::path resolved;
            std::string path_err;
            if (!ResolveSafeClipPath(active_cfg.clips_directory, req_name, resolved, path_err)) {
                fo["file_name"] = req_name;
                fo["file_path"] = "";
                fo["exists"] = false;
                fo["file_size_bytes"] = static_cast<uint64_t>(0);
                fo["in_use_on_air"] = false;
                fo["in_use_cued"] = false;
                fo["safe_to_overwrite"] = false;
                fo["valid"] = false;
                fo["error"] = path_err;
                missing_count++;
                out_files.PushBack(std::move(fo));
                continue;
            }

            std::string resolved_utf8 = PathToUtf8(resolved);
            std::string fn = PathToUtf8(resolved.filename());
            bool in_use_on_air = false, in_use_cued = false;
            CheckPlaylistUsage(pl_items, ToLowerAscii(fn), in_use_on_air, in_use_cued);

            std::error_code ec;
            bool exists = std::filesystem::exists(resolved, ec) && std::filesystem::is_regular_file(resolved, ec);
            uint64_t fsize = exists ? static_cast<uint64_t>(std::filesystem::file_size(resolved, ec)) : 0;

            fo["file_name"] = fn;
            fo["file_path"] = resolved_utf8;
            fo["exists"] = exists;
            fo["file_size_bytes"] = fsize;
            fo["in_use_on_air"] = in_use_on_air;
            fo["in_use_cued"] = in_use_cued;
            fo["safe_to_overwrite"] = (!in_use_on_air && !in_use_cued);

            if (exists) {
                existing_count++;
                if (probe_existing) {
                    ClipMetadata meta = MxfProbe::ProbeFile(resolved_utf8);
                    fo["valid"] = meta.valid;
                    fo["broadcast_compliant"] = meta.broadcast_compliant;
                    fo["duration_frames"] = meta.duration_frames;
                    fo["error"] = meta.error;
                } else {
                    fo["valid"] = (fsize > 0);
                    fo["error"] = "";
                }
            } else {
                missing_count++;
                fo["valid"] = false;
                fo["error"] = "File not found";
            }
            out_files.PushBack(std::move(fo));
        }

        JsonValue res = JsonValue::MakeObject();
        res["clips_directory"] = active_cfg.clips_directory;
        res["clips_disk_free_bytes"] = disk_free;
        res["clips_disk_total_bytes"] = disk_total;
        res["clips_disk_free_gb"] = static_cast<double>(disk_free) / (1024.0 * 1024.0 * 1024.0);
        res["total_checked"] = existing_count + missing_count;
        res["existing_count"] = existing_count;
        res["missing_count"] = missing_count;
        res["files"] = std::move(out_files);
        return res;
    }

    if (method == "playlist.get") {
        auto items = engine_.GetPlaylist();
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& it : items) {
            JsonValue o = JsonValue::MakeObject();
            o["id"] = it.id;
            o["type"] = (it.type == PlaylistItemType::LiveSdi) ? "LIVE" : "CLIP";
            o["title"] = it.title;
            o["file_path"] = it.file_path;
            o["in_frame"] = it.in_frame;
            o["out_frame"] = it.out_frame;
            o["duration_frames"] = it.duration_frames;
            o["duration_tc"] = Timecode::FromFrameCount(it.duration_frames, 25).ToString();
            o["loop"] = it.loop;
            o["state"] = ItemStateToString(it.state);
            o["error_message"] = it.error_message;
            o["logo_file"] = it.logo_file;
            o["category"] = it.category;
            o["file_missing"] = it.file_missing;
            o["warning_text"] = it.warning_text;
            o["start_mode"] = it.start_mode;
            o["end_mode"] = it.end_mode;
            arr.PushBack(std::move(o));
        }
        JsonValue res = JsonValue::MakeObject();
        res["items"] = std::move(arr);
        return res;
    }

    if (method == "playlist.add_clip") {
        std::string path = params.Find("path") ? params.Find("path")->AsString("") : "";
        std::string title = params.Find("title") ? params.Find("title")->AsString("") : "";
        int64_t in_f = params.Find("in_frame") ? params.Find("in_frame")->AsInt(0) : 0;
        int64_t out_f = params.Find("out_frame") ? params.Find("out_frame")->AsInt(-1) : -1;
        bool loop = params.Find("loop") ? params.Find("loop")->AsBool(false) : false;
        std::string logo_file = params.Find("logo_file") ? params.Find("logo_file")->AsString("") : "";
        std::string category = params.Find("category") ? params.Find("category")->AsString("") : "";
        bool allow_missing = params.Find("allow_missing") ? params.Find("allow_missing")->AsBool(false) : false;
        int64_t exp_dur = params.Find("expected_duration_frames") ? params.Find("expected_duration_frames")->AsInt(0) : 0;
        int insert_idx = params.Find("insert_index") ? static_cast<int>(params.Find("insert_index")->AsInt(-1)) : -1;
        std::string start_mode = params.Find("start_mode") ? params.Find("start_mode")->AsString("auto") : "auto";
        std::string end_mode = params.Find("end_mode") ? params.Find("end_mode")->AsString(loop ? "loop" : "next") : (loop ? "loop" : "next");
        std::string id = engine_.AddClipEx(path, title, in_f, out_f, loop || end_mode == "loop", logo_file, category,
                                           allow_missing, exp_dur, insert_idx, &err);
        if (id.empty()) {
            ok = false;
            return JsonValue::MakeObject();
        }
        if (start_mode != "auto" || end_mode != "next") {
            engine_.UpdateItem(id, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, &start_mode, &end_mode);
        }
        JsonValue res = JsonValue::MakeObject();
        res["item_id"] = id;
        return res;
    }

    if (method == "playlist.add_batch") {
        const auto* items_val = params.Find("items");
        if (!items_val || !items_val->IsArray()) {
            ok = false;
            err = "items array is required";
            return JsonValue::MakeObject();
        }
        std::vector<PlaylistEngine::BatchItemSpec> specs;
        specs.reserve(items_val->AsArray().size());
        for (const auto& elem : items_val->AsArray()) {
            if (!elem.IsObject()) continue;
            PlaylistEngine::BatchItemSpec sp;
            sp.is_live = elem.Find("is_live") && elem.Find("is_live")->AsBool(false);
            sp.file_path = elem.Find("path") ? elem.Find("path")->AsString("") : "";
            sp.title = elem.Find("title") ? elem.Find("title")->AsString("") : "";
            sp.in_frame = elem.Find("in_frame") ? elem.Find("in_frame")->AsInt(0) : 0;
            sp.out_frame = elem.Find("out_frame") ? elem.Find("out_frame")->AsInt(-1) : -1;
            sp.loop = elem.Find("loop") && elem.Find("loop")->AsBool(false);
            sp.logo_file = elem.Find("logo_file") ? elem.Find("logo_file")->AsString("") : "";
            sp.category = elem.Find("category") ? elem.Find("category")->AsString("") : "";
            sp.allow_missing = elem.Find("allow_missing") ? elem.Find("allow_missing")->AsBool(true) : true;
            sp.expected_duration_frames = elem.Find("expected_duration_frames") ? elem.Find("expected_duration_frames")->AsInt(0) : 0;
            sp.start_mode = elem.Find("start_mode") ? elem.Find("start_mode")->AsString("auto") : "auto";
            sp.end_mode = elem.Find("end_mode") ? elem.Find("end_mode")->AsString(sp.loop ? "loop" : "next") : (sp.loop ? "loop" : "next");
            specs.push_back(std::move(sp));
        }
        auto ids = engine_.AddItemsBatch(specs);
        JsonValue res = JsonValue::MakeObject();
        res["added"] = static_cast<int64_t>(ids.size());
        res["first_item_id"] = ids.empty() ? "" : ids.front();
        JsonValue id_arr = JsonValue::MakeArray();
        for (const auto& iid : ids) id_arr.PushBack(iid);
        res["item_ids"] = std::move(id_arr);
        return res;
    }

    if (method == "playlist.update_item") {
        std::string id = params.Find("item_id") ? params.Find("item_id")->AsString("") : "";
        std::string title_v, logo_v, cat_v, start_v, end_v;
        int64_t in_v = 0, out_v = -1;
        bool loop_v = false;
        const std::string* p_title = nullptr;
        const std::string* p_logo = nullptr;
        const std::string* p_cat = nullptr;
        const int64_t* p_in = nullptr;
        const int64_t* p_out = nullptr;
        const bool* p_loop = nullptr;
        const std::string* p_start = nullptr;
        const std::string* p_end = nullptr;
        if (auto* v = params.Find("title")) { title_v = v->AsString(""); p_title = &title_v; }
        if (auto* v = params.Find("logo_file")) { logo_v = v->AsString(""); p_logo = &logo_v; }
        if (auto* v = params.Find("category")) { cat_v = v->AsString(""); p_cat = &cat_v; }
        if (auto* v = params.Find("in_frame")) { in_v = v->AsInt(0); p_in = &in_v; }
        if (auto* v = params.Find("out_frame")) { out_v = v->AsInt(-1); p_out = &out_v; }
        if (auto* v = params.Find("loop")) { loop_v = v->AsBool(false); p_loop = &loop_v; }
        if (auto* v = params.Find("start_mode")) { start_v = v->AsString("auto"); p_start = &start_v; }
        if (auto* v = params.Find("end_mode")) { end_v = v->AsString("next"); p_end = &end_v; }
        ok = engine_.UpdateItem(id, p_title, p_logo, p_cat, p_in, p_out, p_loop, &err, p_start, p_end);
        return JsonValue::MakeObject();
    }

    if (method == "playlist.verify_files") {
        int missing = engine_.VerifyPlaylistFiles();
        JsonValue res = JsonValue::MakeObject();
        res["missing_count"] = missing;
        return res;
    }

    if (method == "clips.cleanup_unused") {
        std::vector<std::string> extra_protected;
        if (const auto* arr = params.Find("protected_files"); arr && arr->IsArray()) {
            for (const auto& el : arr->AsArray()) {
                std::string s = el.AsString("");
                if (!s.empty()) extra_protected.push_back(std::move(s));
            }
        }
        int min_age_hours = params.Find("min_age_hours") ? static_cast<int>(params.Find("min_age_hours")->AsInt(24)) : 24;
        bool dry_run = params.Find("dry_run") ? params.Find("dry_run")->AsBool(true) : true;

        auto rep = engine_.CleanupUnusedClips(extra_protected, min_age_hours, dry_run);
        JsonValue res = JsonValue::MakeObject();
        res["dry_run"] = rep.dry_run;
        res["total_scanned"] = rep.total_scanned;
        res["protected_count"] = rep.protected_count;
        res["skipped_recent_count"] = rep.skipped_recent_count;
        res["candidate_count"] = rep.candidate_count;
        res["deleted_count"] = rep.deleted_count;
        res["failed_count"] = rep.failed_count;
        res["candidate_bytes"] = static_cast<int64_t>(rep.candidate_bytes);
        res["freed_bytes"] = static_cast<int64_t>(rep.freed_bytes);
        res["candidate_gb"] = static_cast<double>(rep.candidate_bytes) / (1024.0 * 1024.0 * 1024.0);
        res["freed_gb"] = static_cast<double>(rep.freed_bytes) / (1024.0 * 1024.0 * 1024.0);
        JsonValue samples = JsonValue::MakeArray();
        for (const auto& sf : rep.sample_files) samples.PushBack(sf);
        res["sample_files"] = std::move(samples);
        return res;
    }

    if (method == "playlist.add_live") {
        std::string title = params.Find("title") ? params.Find("title")->AsString("LIVE SDI IN") : "LIVE SDI IN";
        int64_t dur = params.Find("duration_frames") ? params.Find("duration_frames")->AsInt(0) : 0;
        int insert_idx = params.Find("insert_index") ? static_cast<int>(params.Find("insert_index")->AsInt(-1)) : -1;
        std::string logo_file = params.Find("logo_file") ? params.Find("logo_file")->AsString("") : "";
        std::string id = engine_.AddLiveItem(title, dur, insert_idx, logo_file);
        JsonValue res = JsonValue::MakeObject();
        res["item_id"] = id;
        return res;
    }

    if (method == "playlist.remove") {
        std::string id = params.Find("item_id") ? params.Find("item_id")->AsString("") : "";
        ok = engine_.RemoveItem(id);
        if (!ok) err = "Could not remove item (not found or currently On-Air)";
        return JsonValue::MakeObject();
    }

    if (method == "playlist.move") {
        std::string id = params.Find("item_id") ? params.Find("item_id")->AsString("") : "";
        size_t to_idx = params.Find("to_index") ? static_cast<size_t>(params.Find("to_index")->AsInt(0)) : 0;
        ok = engine_.MoveItem(id, to_idx);
        if (!ok) err = "Could not move item";
        return JsonValue::MakeObject();
    }

    if (method == "playlist.clear") {
        engine_.ClearPlaylist();
        return JsonValue::MakeObject();
    }

    if (method == "transport.cue") {
        std::string id = params.Find("item_id") ? params.Find("item_id")->AsString("") : "";
        ok = engine_.CueItem(id, &err);
        return JsonValue::MakeObject();
    }

    if (method == "transport.cue_hold_first") {
        std::string id = params.Find("item_id") ? params.Find("item_id")->AsString("") : "";
        ok = engine_.CueHoldFirst(id, &err);
        return JsonValue::MakeObject();
    }

    if (method == "transport.play") {
        ok = engine_.Play(&err);
        return JsonValue::MakeObject();
    }

    if (method == "transport.pause") {
        engine_.Pause();
        return JsonValue::MakeObject();
    }

    if (method == "transport.stop") {
        engine_.Stop();
        return JsonValue::MakeObject();
    }

    if (method == "transport.next") {
        ok = engine_.TakeNext(&err);
        return JsonValue::MakeObject();
    }

    if (method == "transport.jump") {
        std::string id = params.Find("item_id") ? params.Find("item_id")->AsString("") : "";
        ok = engine_.JumpToItem(id, &err);
        return JsonValue::MakeObject();
    }

    if (method == "transport.take_live") {
        bool en = params.Find("enabled") ? params.Find("enabled")->AsBool(true) : true;
        engine_.SetLiveOverride(en);
        return JsonValue::MakeObject();
    }

    if (method == "transport.emergency_slate") {
        bool en = params.Find("enabled") ? params.Find("enabled")->AsBool(true) : true;
        engine_.SetEmergencySlate(en);
        return JsonValue::MakeObject();
    }

    if (method == "ingest.start") {
        std::string src = params.Find("source") ? params.Find("source")->AsString("sdi_in") : "sdi_in";
        std::string prefix = params.Find("prefix") ? params.Find("prefix")->AsString("INGEST") : "INGEST";
        int seg = params.Find("segment_minutes") ? static_cast<int>(params.Find("segment_minutes")->AsInt(60)) : 60;
        ok = engine_.StartIngest(src, prefix, seg, &err);
        return JsonValue::MakeObject();
    }

    if (method == "ingest.stop") {
        engine_.StopIngest();
        return JsonValue::MakeObject();
    }

    if (method == "hardware.set_bypass") {
        bool en = params.Find("enabled") ? params.Find("enabled")->AsBool(true) : true;
        ok = runner_ ? runner_->SetBypassRelay(en) : hardware_.SetBypassRelay(en);
        return JsonValue::MakeObject();
    }

    if (method == "hardware.enumerate") {
        auto devs = EnumerateVideoDevices();
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& d : devs) {
            JsonValue o = JsonValue::MakeObject();
            o["backend"] = d.backend;
            o["device_index"] = d.device_index;
            o["display_name"] = d.display_name;
            o["serial_number"] = d.serial_number;
            o["num_sdi_ports"] = d.num_sdi_ports;
            o["bidirectional_sdi"] = d.bidirectional_sdi;
            JsonValue parr = JsonValue::MakeArray();
            for (const auto& p : d.ports) {
                JsonValue po = JsonValue::MakeObject();
                po["port_number"] = p.port_number;
                po["direction"] = p.direction;
                po["role"] = p.role;
                po["signal_format"] = p.signal_format;
                po["locked"] = p.locked;
                parr.PushBack(std::move(po));
            }
            o["ports"] = std::move(parr);
            arr.PushBack(std::move(o));
        }
        JsonValue res = JsonValue::MakeObject();
        res["devices"] = std::move(arr);
        return res;
    }

    if (method == "system.get_engine_config") {
        EngineConfig c = runner_ ? runner_->GetActiveConfig() : engine_.Config();
        JsonValue res = JsonValue::MakeObject();
        res["config_path"] = runner_ ? runner_->GetConfigPath() : "";
        res["node_id"] = c.node_id;
        res["role"] = c.role;
        res["clips_directory"] = c.clips_directory;
        res["recordings_directory"] = c.recordings_directory;
        res["state_file"] = c.state_file;
        res["log_directory"] = c.log_directory;
        res["cache_directory"] = c.cache_directory;
        res["log_retention_days"] = c.log_retention_days;
        res["max_log_dir_mb"] = c.max_log_dir_mb;
        res["log_level"] = c.log_level;
        res["ipc_bind_address"] = c.ipc_bind_address;
        res["ipc_port"] = c.ipc_port;
        res["preview_shared_memory"] = c.preview_shared_memory;
        res["backend"] = c.backend;
        res["device_index"] = c.device_index;
        res["video_standard"] = c.format.StandardName();
        res["sdi_output_channel"] = c.sdi_output_channel;
        res["sdi_output_mirror_channel"] = c.sdi_output_mirror_channel;
        res["sdi_input_channel"] = c.sdi_input_channel;
        res["sdi_input_secondary_channel"] = c.sdi_input_secondary_channel;
        res["shared_card_mode"] = c.shared_card_mode;
        res["card_clock_master"] = c.card_clock_master;
        res["shared_live_input_shm"] = c.shared_live_input_shm;
        res["reference_source"] = c.reference_source;
        res["bypass_relay_on_shutdown"] = c.bypass_relay_on_shutdown;
        res["failsafe_mode"] = c.failsafe_mode;
        res["failsafe_clip_path"] = c.failsafe_clip_path;
        res["failsafe_tone_enabled"] = c.failsafe_tone_enabled;
        res["auto_resume_state"] = c.auto_resume_state;
        res["auto_skip_on_fault"] = c.auto_skip_on_fault;
        res["black_alarm_sec"] = c.black_alarm_sec;
        res["black_autoskip_sec"] = c.black_autoskip_sec;
        res["black_with_audio_autoskip_sec"] = c.black_with_audio_autoskip_sec;
        res["freeze_alarm_sec"] = c.freeze_alarm_sec;
        res["freeze_autoskip_sec"] = c.freeze_autoskip_sec;
        res["freeze_with_audio_warn_sec"] = c.freeze_with_audio_warn_sec;
        res["decode_stall_alarm_ms"] = c.decode_stall_alarm_ms;
        res["decode_stall_autoskip_ms"] = c.decode_stall_autoskip_ms;
        res["silence_alarm_sec"] = c.silence_alarm_sec;
        res["logo_directory"] = c.graphics.logo.logo_directory;
        res["banner_directory"] = c.graphics.banner.banner_directory;
        return res;
    }

    if (method == "system.save_engine_config") {
        if (!runner_) {
            ok = false;
            err = "Engine config update unavailable in standalone test mode";
            return JsonValue::MakeObject();
        }
        EngineConfig c = runner_->GetActiveConfig();
        if (auto* v = params.Find("node_id")) c.node_id = v->AsString(c.node_id);
        if (auto* v = params.Find("role")) c.role = v->AsString(c.role);
        if (auto* v = params.Find("clips_directory")) c.clips_directory = v->AsString(c.clips_directory);
        if (auto* v = params.Find("recordings_directory")) c.recordings_directory = v->AsString(c.recordings_directory);
        if (auto* v = params.Find("state_file")) c.state_file = v->AsString(c.state_file);
        if (auto* v = params.Find("log_directory")) c.log_directory = v->AsString(c.log_directory);
        if (auto* v = params.Find("cache_directory")) c.cache_directory = v->AsString(c.cache_directory);
        if (auto* v = params.Find("log_retention_days")) c.log_retention_days = static_cast<int>(v->AsInt(c.log_retention_days));
        if (auto* v = params.Find("max_log_dir_mb")) c.max_log_dir_mb = static_cast<int>(v->AsInt(c.max_log_dir_mb));
        if (auto* v = params.Find("log_level")) c.log_level = v->AsString(c.log_level);
        if (auto* v = params.Find("ipc_bind_address")) c.ipc_bind_address = v->AsString(c.ipc_bind_address);
        if (auto* v = params.Find("ipc_port")) c.ipc_port = static_cast<int>(v->AsInt(c.ipc_port));
        if (auto* v = params.Find("backend")) c.backend = v->AsString(c.backend);
        if (auto* v = params.Find("device_index")) c.device_index = static_cast<int>(v->AsInt(c.device_index));
        if (auto* v = params.Find("sdi_output_channel")) c.sdi_output_channel = static_cast<int>(v->AsInt(c.sdi_output_channel));
        if (auto* v = params.Find("sdi_output_mirror_channel")) c.sdi_output_mirror_channel = static_cast<int>(v->AsInt(c.sdi_output_mirror_channel));
        if (auto* v = params.Find("sdi_input_channel")) c.sdi_input_channel = static_cast<int>(v->AsInt(c.sdi_input_channel));
        if (auto* v = params.Find("sdi_input_secondary_channel")) c.sdi_input_secondary_channel = static_cast<int>(v->AsInt(c.sdi_input_secondary_channel));
        if (auto* v = params.Find("shared_card_mode")) c.shared_card_mode = v->AsBool(c.shared_card_mode);
        if (auto* v = params.Find("card_clock_master")) c.card_clock_master = v->AsBool(c.card_clock_master);
        if (auto* v = params.Find("shared_live_input_shm")) c.shared_live_input_shm = v->AsString(c.shared_live_input_shm);
        if (auto* v = params.Find("reference_source")) c.reference_source = v->AsString(c.reference_source);
        if (auto* v = params.Find("bypass_relay_on_shutdown")) c.bypass_relay_on_shutdown = v->AsBool(c.bypass_relay_on_shutdown);
        if (auto* v = params.Find("failsafe_mode")) c.failsafe_mode = v->AsString(c.failsafe_mode);
        if (auto* v = params.Find("failsafe_clip_path")) c.failsafe_clip_path = v->AsString(c.failsafe_clip_path);
        if (auto* v = params.Find("failsafe_tone_enabled")) c.failsafe_tone_enabled = v->AsBool(c.failsafe_tone_enabled);
        if (auto* v = params.Find("auto_resume_state")) c.auto_resume_state = v->AsBool(c.auto_resume_state);
        if (auto* v = params.Find("auto_skip_on_fault")) c.auto_skip_on_fault = v->AsBool(c.auto_skip_on_fault);
        if (auto* v = params.Find("black_alarm_sec")) c.black_alarm_sec = static_cast<int>(v->AsInt(c.black_alarm_sec));
        if (auto* v = params.Find("black_autoskip_sec")) c.black_autoskip_sec = static_cast<int>(v->AsInt(c.black_autoskip_sec));
        if (auto* v = params.Find("black_with_audio_autoskip_sec")) c.black_with_audio_autoskip_sec = static_cast<int>(v->AsInt(c.black_with_audio_autoskip_sec));
        if (auto* v = params.Find("freeze_alarm_sec")) c.freeze_alarm_sec = static_cast<int>(v->AsInt(c.freeze_alarm_sec));
        if (auto* v = params.Find("freeze_autoskip_sec")) c.freeze_autoskip_sec = static_cast<int>(v->AsInt(c.freeze_autoskip_sec));
        if (auto* v = params.Find("freeze_with_audio_warn_sec")) c.freeze_with_audio_warn_sec = static_cast<int>(v->AsInt(c.freeze_with_audio_warn_sec));
        if (auto* v = params.Find("decode_stall_alarm_ms")) c.decode_stall_alarm_ms = static_cast<int>(v->AsInt(c.decode_stall_alarm_ms));
        if (auto* v = params.Find("decode_stall_autoskip_ms")) c.decode_stall_autoskip_ms = static_cast<int>(v->AsInt(c.decode_stall_autoskip_ms));
        if (auto* v = params.Find("silence_alarm_sec")) c.silence_alarm_sec = static_cast<int>(v->AsInt(c.silence_alarm_sec));

        bool restart_req = false;
        ok = runner_->UpdateEngineConfig(c, &restart_req, &err);
        JsonValue res = JsonValue::MakeObject();
        res["saved"] = ok;
        res["restart_required"] = restart_req;
        res["config_path"] = runner_->GetConfigPath();
        return res;
    }

    if (method == "hardware.get_config") {
        EngineConfig c = runner_ ? runner_->GetActiveConfig() : engine_.Config();
        JsonValue res = JsonValue::MakeObject();
        res["backend"] = c.backend;
        res["device_index"] = c.device_index;
        res["video_standard"] = c.format.StandardName();
        res["audio_channels"] = c.format.audio_channels;
        res["sdi_output_channel"] = c.sdi_output_channel;
        res["sdi_output_mirror_channel"] = c.sdi_output_mirror_channel;
        res["sdi_input_channel"] = c.sdi_input_channel;
        res["sdi_input_secondary_channel"] = c.sdi_input_secondary_channel;
        res["reference_source"] = c.reference_source;
        res["clips_directory"] = c.clips_directory;
        res["recordings_directory"] = c.recordings_directory;
        return res;
    }

    if (method == "hardware.apply_config") {
        if (!runner_) {
            ok = false;
            err = "Hot-reconfigure unavailable in standalone test mode";
            return JsonValue::MakeObject();
        }
        EngineConfig c = runner_->GetActiveConfig();
        if (auto* v = params.Find("backend")) c.backend = v->AsString(c.backend);
        if (auto* v = params.Find("device_index")) c.device_index = static_cast<int>(v->AsInt(c.device_index));
        if (auto* v = params.Find("sdi_output_channel")) c.sdi_output_channel = static_cast<int>(v->AsInt(c.sdi_output_channel));
        if (auto* v = params.Find("sdi_output_mirror_channel")) c.sdi_output_mirror_channel = static_cast<int>(v->AsInt(c.sdi_output_mirror_channel));
        if (auto* v = params.Find("sdi_input_channel")) c.sdi_input_channel = static_cast<int>(v->AsInt(c.sdi_input_channel));
        if (auto* v = params.Find("sdi_input_secondary_channel")) c.sdi_input_secondary_channel = static_cast<int>(v->AsInt(c.sdi_input_secondary_channel));
        if (auto* v = params.Find("reference_source")) c.reference_source = v->AsString(c.reference_source);
        if (auto* v = params.Find("clips_directory")) c.clips_directory = v->AsString(c.clips_directory);
        if (auto* v = params.Find("recordings_directory")) c.recordings_directory = v->AsString(c.recordings_directory);

        ok = runner_->ApplyHardwareConfig(c, &err);
        return JsonValue::MakeObject();
    }

    if (method == "health.reset") {
        if (runner_) runner_->ResetHealthCounters();
        else engine_.ResetHealthCounters();
        return JsonValue::MakeObject();
    }

    if (method == "preview.get_frame") {
        JsonValue res = JsonValue::MakeObject();
        std::string pb64, sb64;
        uint64_t seq = 0;
        if (preview_) {
            preview_->GetLatestJpegsBase64(pb64, sb64, seq);
        }
        res["seq"] = seq;
        res["program_jpeg"] = std::move(pb64);
        res["sdi_in_jpeg"] = std::move(sb64);
        return res;
    }

    // ========================================================================
    // Broadcast Graphics / CG Overlays (Logo, Clock, HTML/Imsakiye)
    // ========================================================================
    if (method == "graphics.get_state") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        GraphicsConfig gc = comp->GetConfig();
        GraphicsStatus gs = comp->GetStatus();

        JsonValue res = JsonValue::MakeObject();
        res["show_on_standby"] = gc.show_on_standby;
        res["last_composite_ms"] = gs.last_composite_ms;

        JsonValue lg = JsonValue::MakeObject();
        lg["enabled"] = gc.logo.enabled;
        lg["logo_directory"] = gc.logo.logo_directory;
        lg["file_path"] = gc.logo.file_path;
        lg["offset_x"] = gc.logo.offset_x;
        lg["offset_y"] = gc.logo.offset_y;
        lg["opacity"] = static_cast<double>(gc.logo.opacity);
        lg["fade_ms"] = gc.logo.fade_ms;
        lg["loaded"] = gs.logo_loaded;
        lg["loading"] = gs.logo_loading;
        lg["frame_count"] = gs.logo_frame_count;
        lg["width"] = gs.logo_width;
        lg["height"] = gs.logo_height;
        lg["error"] = gs.logo_error;
        res["logo"] = std::move(lg);

        JsonValue ck = JsonValue::MakeObject();
        ck["enabled"] = gc.clock.enabled;
        ck["x"] = gc.clock.x;
        ck["y"] = gc.clock.y;
        ck["font_family"] = gc.clock.font_family;
        ck["font_size"] = gc.clock.font_size;
        ck["bold"] = gc.clock.bold;
        ck["format"] = gc.clock.format;
        ck["text_color"] = gc.clock.text_color;
        ck["box_enabled"] = gc.clock.box_enabled;
        ck["box_color"] = gc.clock.box_color;
        ck["box_opacity"] = static_cast<double>(gc.clock.box_opacity);
        ck["shadow_enabled"] = gc.clock.shadow_enabled;
        ck["opacity"] = static_cast<double>(gc.clock.opacity);
        ck["fade_ms"] = gc.clock.fade_ms;
        ck["current_text"] = gs.clock_text;
        res["clock"] = std::move(ck);

        JsonValue ht = JsonValue::MakeObject();
        ht["enabled"] = gc.html.enabled;
        ht["url"] = gc.html.url;
        ht["offset_x"] = gc.html.offset_x;
        ht["offset_y"] = gc.html.offset_y;
        ht["opacity"] = static_cast<double>(gc.html.opacity);
        ht["fade_ms"] = gc.html.fade_ms;
        ht["renderer_running"] = gs.html_renderer_running;
        ht["ready"] = gs.html_ready;
        ht["frame_seq"] = gs.html_frame_seq;
        ht["status"] = gs.html_status;
        res["html"] = std::move(ht);

        JsonValue bn = JsonValue::MakeObject();
        bn["enabled"] = gc.banner.enabled;
        bn["banner_directory"] = gc.banner.banner_directory;
        bn["file_path"] = gc.banner.file_path;
        bn["loop"] = gc.banner.loop;
        bn["offset_x"] = gc.banner.offset_x;
        bn["offset_y"] = gc.banner.offset_y;
        bn["opacity"] = static_cast<double>(gc.banner.opacity);
        bn["fade_ms"] = gc.banner.fade_ms;
        bn["playing"] = gs.banner_playing;
        bn["frame_index"] = gs.banner_frame_index;
        bn["total_frames"] = gs.banner_total_frames;
        bn["error"] = gs.banner_error;
        res["banner"] = std::move(bn);

        JsonValue sb = JsonValue::MakeObject();
        sb["enabled"] = gc.subtitle.enabled;
        sb["text"] = gc.subtitle.text;
        sb["scroll_enabled"] = gc.subtitle.scroll_enabled;
        sb["scroll_speed"] = gc.subtitle.scroll_speed;
        sb["y"] = gc.subtitle.y;
        sb["bar_height"] = gc.subtitle.bar_height;
        sb["bg_color"] = gc.subtitle.bg_color;
        sb["bg_opacity"] = static_cast<double>(gc.subtitle.bg_opacity);
        sb["text_color"] = gc.subtitle.text_color;
        sb["font_family"] = gc.subtitle.font_family;
        sb["font_size"] = gc.subtitle.font_size;
        sb["bold"] = gc.subtitle.bold;
        sb["opacity"] = static_cast<double>(gc.subtitle.opacity);
        sb["fade_ms"] = gc.subtitle.fade_ms;
        res["subtitle"] = std::move(sb);
        return res;
    }

    if (method == "graphics.list_logos") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        std::string dir = params.Find("directory") ? params.Find("directory")->AsString("") : "";
        auto files = comp->ListLogos(dir);
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& f : files) {
            JsonValue o = JsonValue::MakeObject();
            o["file_name"] = f.file_name;
            o["full_path"] = f.full_path;
            o["size_bytes"] = f.size_bytes;
            o["is_animated"] = f.is_animated;
            arr.PushBack(std::move(o));
        }
        JsonValue res = JsonValue::MakeObject();
        res["directory"] = dir.empty() ? comp->GetConfig().logo.logo_directory : dir;
        res["files"] = std::move(arr);
        return res;
    }

    if (method == "graphics.list_fonts") {
        auto fonts = OverlayCompositor::ListSystemFonts();
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& f : fonts) arr.PushBack(f);
        JsonValue res = JsonValue::MakeObject();
        res["fonts"] = std::move(arr);
        return res;
    }

    if (method == "graphics.set_logo") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        LogoOverlayConfig lc = comp->GetConfig().logo;
        if (auto* v = params.Find("enabled")) lc.enabled = v->AsBool(lc.enabled);
        if (auto* v = params.Find("logo_directory")) lc.logo_directory = v->AsString(lc.logo_directory);
        if (auto* v = params.Find("file_path")) lc.file_path = v->AsString(lc.file_path);
        if (auto* v = params.Find("offset_x")) lc.offset_x = static_cast<int>(v->AsInt(lc.offset_x));
        if (auto* v = params.Find("offset_y")) lc.offset_y = static_cast<int>(v->AsInt(lc.offset_y));
        if (auto* v = params.Find("opacity")) lc.opacity = static_cast<float>(v->AsDouble(lc.opacity));
        if (auto* v = params.Find("fade_ms")) lc.fade_ms = static_cast<int>(v->AsInt(lc.fade_ms));

        ok = comp->SetLogoConfig(lc, &err);
        if (ok && runner_) {
            runner_->PersistGraphicsConfig(comp->GetConfig());
        }
        return JsonValue::MakeObject();
    }

    if (method == "graphics.set_clock") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        ClockOverlayConfig cc = comp->GetConfig().clock;
        if (auto* v = params.Find("enabled")) cc.enabled = v->AsBool(cc.enabled);
        if (auto* v = params.Find("x")) cc.x = static_cast<int>(v->AsInt(cc.x));
        if (auto* v = params.Find("y")) cc.y = static_cast<int>(v->AsInt(cc.y));
        if (auto* v = params.Find("font_family")) cc.font_family = v->AsString(cc.font_family);
        if (auto* v = params.Find("font_size")) cc.font_size = static_cast<int>(v->AsInt(cc.font_size));
        if (auto* v = params.Find("bold")) cc.bold = v->AsBool(cc.bold);
        if (auto* v = params.Find("format")) cc.format = v->AsString(cc.format);
        if (auto* v = params.Find("text_color")) cc.text_color = v->AsString(cc.text_color);
        if (auto* v = params.Find("box_enabled")) cc.box_enabled = v->AsBool(cc.box_enabled);
        if (auto* v = params.Find("box_color")) cc.box_color = v->AsString(cc.box_color);
        if (auto* v = params.Find("box_opacity")) cc.box_opacity = static_cast<float>(v->AsDouble(cc.box_opacity));
        if (auto* v = params.Find("shadow_enabled")) cc.shadow_enabled = v->AsBool(cc.shadow_enabled);
        if (auto* v = params.Find("opacity")) cc.opacity = static_cast<float>(v->AsDouble(cc.opacity));
        if (auto* v = params.Find("fade_ms")) cc.fade_ms = static_cast<int>(v->AsInt(cc.fade_ms));

        ok = comp->SetClockConfig(cc, &err);
        if (ok && runner_) {
            runner_->PersistGraphicsConfig(comp->GetConfig());
        }
        return JsonValue::MakeObject();
    }

    if (method == "graphics.set_html") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        HtmlOverlayConfig hc = comp->GetConfig().html;
        if (auto* v = params.Find("enabled")) hc.enabled = v->AsBool(hc.enabled);
        if (auto* v = params.Find("url")) hc.url = v->AsString(hc.url);
        if (auto* v = params.Find("offset_x")) hc.offset_x = static_cast<int>(v->AsInt(hc.offset_x));
        if (auto* v = params.Find("offset_y")) hc.offset_y = static_cast<int>(v->AsInt(hc.offset_y));
        if (auto* v = params.Find("opacity")) hc.opacity = static_cast<float>(v->AsDouble(hc.opacity));
        if (auto* v = params.Find("fade_ms")) hc.fade_ms = static_cast<int>(v->AsInt(hc.fade_ms));
        bool reload = params.Find("reload") ? params.Find("reload")->AsBool(false) : false;

        ok = comp->SetHtmlConfig(hc, reload, &err);
        if (runner_) {
            runner_->PersistGraphicsConfig(comp->GetConfig());
        }
        return JsonValue::MakeObject();
    }

    if (method == "graphics.reload_html") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        ok = comp->ReloadHtml(&err);
        return JsonValue::MakeObject();
    }

    if (method == "graphics.list_banners") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        std::string dir = params.Find("directory") ? params.Find("directory")->AsString("") : "";
        auto files = comp->ListBanners(dir);
        JsonValue arr = JsonValue::MakeArray();
        for (const auto& f : files) {
            JsonValue o = JsonValue::MakeObject();
            o["file_name"] = f.file_name;
            o["full_path"] = f.full_path;
            o["size_bytes"] = f.size_bytes;
            o["is_animated"] = f.is_animated;
            arr.PushBack(std::move(o));
        }
        JsonValue res = JsonValue::MakeObject();
        res["directory"] = dir.empty() ? comp->GetConfig().banner.banner_directory : dir;
        res["files"] = std::move(arr);
        return res;
    }

    if (method == "graphics.set_banner") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        BannerOverlayConfig bc = comp->GetConfig().banner;
        if (auto* v = params.Find("enabled")) bc.enabled = v->AsBool(bc.enabled);
        if (auto* v = params.Find("banner_directory")) bc.banner_directory = v->AsString(bc.banner_directory);
        if (auto* v = params.Find("file_path")) bc.file_path = v->AsString(bc.file_path);
        if (auto* v = params.Find("loop")) bc.loop = v->AsBool(bc.loop);
        if (auto* v = params.Find("offset_x")) bc.offset_x = static_cast<int>(v->AsInt(bc.offset_x));
        if (auto* v = params.Find("offset_y")) bc.offset_y = static_cast<int>(v->AsInt(bc.offset_y));
        if (auto* v = params.Find("opacity")) bc.opacity = static_cast<float>(v->AsDouble(bc.opacity));
        if (auto* v = params.Find("fade_ms")) bc.fade_ms = static_cast<int>(v->AsInt(bc.fade_ms));
        bool restart = params.Find("restart") ? params.Find("restart")->AsBool(false) : false;

        ok = comp->SetBannerConfig(bc, restart, &err);
        if (ok && runner_) {
            runner_->PersistGraphicsConfig(comp->GetConfig());
        }
        return JsonValue::MakeObject();
    }

    if (method == "graphics.set_subtitle") {
        OverlayCompositor* comp = runner_ ? runner_->GetCompositor() : nullptr;
        if (!comp) {
            ok = false;
            err = "OverlayCompositor unavailable";
            return JsonValue::MakeObject();
        }
        SubtitleOverlayConfig sc = comp->GetConfig().subtitle;
        if (auto* v = params.Find("enabled")) sc.enabled = v->AsBool(sc.enabled);
        if (auto* v = params.Find("text")) sc.text = v->AsString(sc.text);
        if (auto* v = params.Find("scroll_enabled")) sc.scroll_enabled = v->AsBool(sc.scroll_enabled);
        if (auto* v = params.Find("scroll_speed")) sc.scroll_speed = static_cast<int>(v->AsInt(sc.scroll_speed));
        if (auto* v = params.Find("y")) sc.y = static_cast<int>(v->AsInt(sc.y));
        if (auto* v = params.Find("bar_height")) sc.bar_height = static_cast<int>(v->AsInt(sc.bar_height));
        if (auto* v = params.Find("bg_color")) sc.bg_color = v->AsString(sc.bg_color);
        if (auto* v = params.Find("bg_opacity")) sc.bg_opacity = static_cast<float>(v->AsDouble(sc.bg_opacity));
        if (auto* v = params.Find("text_color")) sc.text_color = v->AsString(sc.text_color);
        if (auto* v = params.Find("font_family")) sc.font_family = v->AsString(sc.font_family);
        if (auto* v = params.Find("font_size")) sc.font_size = static_cast<int>(v->AsInt(sc.font_size));
        if (auto* v = params.Find("bold")) sc.bold = v->AsBool(sc.bold);
        if (auto* v = params.Find("opacity")) sc.opacity = static_cast<float>(v->AsDouble(sc.opacity));
        if (auto* v = params.Find("fade_ms")) sc.fade_ms = static_cast<int>(v->AsInt(sc.fade_ms));

        ok = comp->SetSubtitleConfig(sc, &err);
        if (ok && runner_) {
            runner_->PersistGraphicsConfig(comp->GetConfig());
        }
        return JsonValue::MakeObject();
    }

    ok = false;
    err = "Unknown method: " + method;
    return JsonValue::MakeObject();
}

} // namespace broadcast
