#include "broadcast/core/config.hpp"
#include "broadcast/core/frame_pool.hpp"
#include "broadcast/core/json.hpp"
#include "broadcast/core/logger.hpp"
#include "broadcast/core/spsc_ring_buffer.hpp"
#include "broadcast/core/types.hpp"
#include "broadcast/graphics/overlay_compositor.hpp"
#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/ipc/control_server.hpp"
#include "broadcast/ipc/preview_shm.hpp"
#include "broadcast/media/mxf_probe.hpp"
#include "broadcast/media/mxf_reader.hpp"
#include "broadcast/media/mxf_writer.hpp"
#include "broadcast/scheduler/failsafe_generator.hpp"
#include "broadcast/scheduler/playlist_engine.hpp"

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#endif

#include <chrono>
#include <cmath>
#include <filesystem>
#include <iostream>
#include <thread>

using namespace broadcast;

#define REQUIRE(cond, msg)                                                           \
    do {                                                                             \
        if (!(cond)) {                                                               \
            std::cerr << "[FAIL] " << msg << " (line " << __LINE__ << ")\n";        \
            return 1;                                                                \
        }                                                                            \
    } while (0)

int main() {
    Logger::Instance().Initialize("logs", LogLevel::Info, true);
    std::cout << "=== Broadcast Video Engine Automated Verification Suite ===\n";

    // 1. Timecode & SMPTE RP188 BCD tests
    {
        Timecode tc = Timecode::FromFrameCount(25 * 3600 + 25 * 120 + 25 * 3 + 17, 25);
        REQUIRE(tc.ToString() == "01:02:03:17", "Timecode FromFrameCount mismatch: " + tc.ToString());
        REQUIRE(tc.ToFrameCount() == (25 * 3600 + 25 * 120 + 25 * 3 + 17), "Timecode roundtrip mismatch");
        REQUIRE(tc.ToRp188Bcd() == 0x01020317u, "RP188 BCD encoding mismatch");
        Timecode parsed;
        REQUIRE(Timecode::TryParse("10:20:30:24", parsed, 25), "Timecode TryParse failed");
        parsed.Increment();
        REQUIRE(parsed.ToString() == "10:20:31:00", "Timecode rollover failed");
        std::cout << "[PASS] 1. SMPTE 12M Timecode & RP188 BCD\n";
    }

    // 2. FramePool & Lock-Free SPSC Ring Buffer tests
    {
        auto spec = VideoFormatSpec::FromString("1080i50", 8);
        REQUIRE(spec.width == 1920 && spec.height == 1080 && spec.samples_per_frame == 1920, "1080i50 spec invalid");
        auto pool = FramePool::Create(spec, 8);
        SpscRingBuffer<MediaFramePtr> ring(4);
        for (int i = 0; i < 4; ++i) {
            auto f = pool->Acquire();
            f->frame_index = i;
            REQUIRE(ring.TryPush(f), "Ring push failed");
        }
        REQUIRE(pool->InUse() == 4, "Pool in-use tracking mismatch");
        for (int i = 0; i < 4; ++i) {
            MediaFramePtr out;
            REQUIRE(ring.TryPop(out) && out->frame_index == i, "Ring pop order mismatch");
        }
        REQUIRE(pool->InUse() == 0, "Pool release tracking mismatch");
        REQUIRE(pool->OverflowAllocations() == 0, "Unexpected pool overflow");
        std::cout << "[PASS] 2. FramePool & Wait-Free SPSC Ring Buffer\n";
    }

    // 3. MXF OP1a XDCAM HD422 50Mbps Write -> Probe -> Frame-Accurate Read roundtrip
    std::filesystem::path test_dir = std::filesystem::current_path() / "test_clips_verify";
    std::filesystem::remove_all(test_dir);
    std::filesystem::create_directories(test_dir);

    std::string clip1_path;
    std::string clip2_path;
    {
        auto spec = VideoFormatSpec::FromString("1080i50", 8);
        auto pool = FramePool::Create(spec, 32);

        auto write_test_clip = [&](const std::string& prefix, int num_frames, const std::string& label, std::string& out_file) -> bool {
            MxfWriter writer;
            MxfWriterConfig wcfg;
            wcfg.format = spec;
            wcfg.output_directory = test_dir.string();
            wcfg.file_prefix = prefix;
            wcfg.segment_minutes = 0;
            wcfg.audio_channels = 8;
            std::string err;
            if (!writer.Start(wcfg, &err)) {
                std::cerr << "MxfWriter Start error: " << err << "\n";
                return false;
            }
            for (int i = 0; i < num_frames; ++i) {
                auto f = pool->Acquire();
                f->timecode = Timecode::FromFrameCount(25 * 36000 + i, 25); // 10:00:00:00
                FailsafeGenerator::FillEbuColorBars(*f, true, i, label + " " + f->timecode.ToString());
                while (!writer.PushFrame(f)) {
                    std::this_thread::sleep_for(std::chrono::milliseconds(5));
                }
            }
            writer.Stop();
            auto st = writer.GetStatus();
            out_file = st.current_file;
            return !out_file.empty() && st.frames_written == static_cast<uint64_t>(num_frames);
        };

        REQUIRE(write_test_clip("CLIP_A", 50, "CLIP A 1080I50", clip1_path), "Failed writing CLIP_A MXF");
        REQUIRE(write_test_clip("CLIP_B", 50, "CLIP B 1080I50", clip2_path), "Failed writing CLIP_B MXF");

        ClipMetadata meta = MxfProbe::ProbeFile(clip1_path);
        REQUIRE(meta.valid, "MxfProbe failed on generated MXF: " + meta.error);
        REQUIRE(meta.width == 1920 && meta.height == 1080, "Probed dimensions mismatch");
        REQUIRE(meta.video_codec == "mpeg2video", "Expected mpeg2video XDCAM HD422, got: " + meta.video_codec);
        REQUIRE(meta.total_audio_channels == 8 && meta.audio_sample_rate == 48000, "Expected 8ch 48kHz PCM audio");
        REQUIRE(meta.broadcast_compliant, "Generated MXF did not pass broadcast compliance check: " + meta.compliance_note);

        // Read back frame-accurately and check audio level (-18 dBFS tone on Ch1-2)
        MxfReader reader;
        std::string rerr;
        REQUIRE(reader.Open(clip1_path, spec, &rerr), "MxfReader Open failed: " + rerr);
        auto rf = pool->Acquire();
        int read_count = 0;
        float max_ch0_db = -96.0f;
        bool eof = false;
        while (reader.ReadNextFrame(*rf, &eof)) {
            read_count++;
            if (rf->audio_peak_dbfs[0] > max_ch0_db) max_ch0_db = rf->audio_peak_dbfs[0];
        }
        REQUIRE(read_count >= 48 && read_count <= 52, "Unexpected decoded frame count: " + std::to_string(read_count));
        REQUIRE(max_ch0_db > -22.0f && max_ch0_db < -14.0f, "Expected ~-18 dBFS EBU test tone, got: " + std::to_string(max_ch0_db));
        std::cout << "[PASS] 3. MXF OP1a XDCAM HD422 50Mbps Write -> Probe -> Read (" << read_count
                  << " frames, Ch1 peak=" << max_ch0_db << " dBFS)\n";
    }

    // 4. End-to-End Playout + Gapless Clip Switch + Live Pass-through + SDI Ingest + Virtual Clock + Preview SHM
    {
        EngineConfig cfg;
        cfg.clips_directory = test_dir.string();
        cfg.recordings_directory = (test_dir / "rec").string();
        cfg.state_file = (test_dir / "state.json").string();
        cfg.backend = "virtual";
        cfg.preroll_frames = 30;
        cfg.auto_resume_state = false;

        PlaylistEngine engine(cfg);
        REQUIRE(engine.Initialize(), "PlaylistEngine Initialize failed");

        PreviewShmPublisher shm;
        REQUIRE(shm.Start("Local\\BroadcastEngine_TestPreview_v1", 1920, 1080, 320, 180), "PreviewShm Start failed");
        engine.SetPreviewCallback([&](const MediaFramePtr& p, const MediaFramePtr& s) {
            shm.SubmitFrames(p, s);
        });

        auto hw = CreateVideoIOBackend("virtual");
        std::string err;
        REQUIRE(hw->Initialize(cfg, engine.Pool(), &err), "Virtual backend init failed");
        REQUIRE(hw->Start(
            [&](int64_t seq) { return engine.PullProgramFrame(seq); },
            [&](MediaFramePtr f) { engine.PushCapturedFrame(std::move(f)); },
            &err), "Virtual backend start failed");

        ControlServer rpc(engine, *hw);
        REQUIRE(rpc.Start("127.0.0.1", 19550), "ControlServer Start failed");

        // Add 2 MXF clips (2s each = 4s total) + start Program MXF Aircheck recording
        std::string id1 = engine.AddClip(clip1_path, 0, -1, false, &err);
        std::string id2 = engine.AddClip(clip2_path, 0, -1, false, &err);
        REQUIRE(!id1.empty() && !id2.empty(), "Failed adding clips to rundown");

        REQUIRE(engine.StartIngest("program", "AIRCHECK_TEST", 0, &err), "StartIngest failed: " + err);
        REQUIRE(engine.Play(&err), "Play failed: " + err);

        // Let CLIP_A play seamlessly into CLIP_B (~3.0 seconds)
        std::this_thread::sleep_for(std::chrono::milliseconds(3000));

        // Toggle Live SDI Pass-through for 0.8s
        engine.SetLiveOverride(true);
        std::this_thread::sleep_for(std::chrono::milliseconds(800));
        engine.SetLiveOverride(false);

        auto tel = engine.GetTelemetry();
        auto hst = hw->GetStatus();
        engine.StopIngest();

        std::string recorded_mxf = tel.ingest.current_file;
        REQUIRE(tel.gapless_switches >= 1, "Expected >= 1 gapless switch from CLIP_A to CLIP_B");
        REQUIRE(tel.underrun_frames == 0, "Expected 0 playout underruns, got: " + std::to_string(tel.underrun_frames));
        REQUIRE(hst.output_dropped_frames == 0, "Expected 0 hardware dropped frames");
        REQUIRE(hst.avg_frame_jitter_ms < 2.5, "Clock jitter too high: " + std::to_string(hst.avg_frame_jitter_ms));

        // Verify recorded Aircheck MXF is a valid 1080i50 broadcast MXF!
        ClipMetadata rec_meta = MxfProbe::ProbeFile(recorded_mxf);
        REQUIRE(rec_meta.valid && rec_meta.broadcast_compliant && rec_meta.duration_frames >= 70,
                "Recorded aircheck MXF invalid or too short");

        std::cout << "[PASS] 4. End-to-End Playout + Gapless Switch (" << tel.gapless_switches
                  << ") + Live Switch + Aircheck MXF (" << rec_meta.duration_frames
                  << " frames, jitter=" << hst.avg_frame_jitter_ms << " ms, drops=0)\n";

        rpc.Stop();
        hw->Stop();
        hw->Shutdown();
        engine.SetPreviewCallback(nullptr);
        engine.Shutdown();
        shm.Stop();
    }

    // ------------------------------------------------------------------------
    // 5. Broadcast CG Overlay Compositor (Rec.709 UYVY+Alpha Sprite & Clock)
    // ------------------------------------------------------------------------
    {
        auto fmt = VideoFormatSpec::FromString("1080i50", 8);
        MediaFrame frame;
        frame.format = fmt;
        frame.video_data.resize(fmt.video_buffer_size(), 0);
        frame.audio_data.resize(fmt.audio_buffer_samples(), 0);
        FailsafeGenerator::FillBlack(frame);

        // Verify bounding-box crop & Rec.709 white alpha blend on black UYVY
        std::vector<uint8_t> rgba(1920u * 1080u * 4u, 0);
        for (int y = 40; y < 80; ++y) {
            for (int x = 100; x < 200; ++x) {
                size_t off = (static_cast<size_t>(y) * 1920u + static_cast<size_t>(x)) * 4u;
                rgba[off + 0] = 255;
                rgba[off + 1] = 255;
                rgba[off + 2] = 255;
                rgba[off + 3] = 255;
            }
        }
        UyvaSprite sp = OverlayCompositor::BuildSpriteFromPixels(rgba.data(), 1920, 1080, 1920 * 4, false, false);
        REQUIRE(sp.x == 100 && sp.y == 40 && sp.w == 100 && sp.h == 40, "Unexpected sprite bounding box");
        OverlayCompositor::BlendSpriteOntoUyvy(frame.video_data.data(), 1920, 1080, fmt.video_line_stride(), sp, 0, 0, 256);
        const uint8_t* p = frame.video_data.data() + static_cast<size_t>(60) * fmt.video_line_stride() + 120 * 2;
        REQUIRE(p[0] == 128 && p[1] >= 234 && p[2] == 128 && p[3] >= 234, "Rec.709 white blend mismatch");

        GraphicsConfig gc;
        gc.clock.enabled = true;
        gc.clock.x = 60;
        gc.clock.y = 920;
        gc.clock.font_size = 48;
        gc.clock.fade_ms = 0;
        gc.subtitle.enabled = true;
        gc.subtitle.text = "SON DAKIKA — Broadcast TV 1080i50 Altyazi Testi";
        gc.subtitle.bar_height = 68;
        gc.subtitle.y = 985;
        gc.subtitle.bg_color = "#FFFFFF";
        gc.subtitle.text_color = "#0F172A";
        gc.subtitle.fade_ms = 0;

        OverlayCompositor comp;
        REQUIRE(comp.Initialize(fmt, gc), "OverlayCompositor::Initialize failed");
        comp.CompositeInPlace(frame);
        auto st = comp.GetStatus();
        REQUIRE(!st.clock_text.empty(), "Clock text not rendered");
        REQUIRE(st.subtitle_enabled && !st.subtitle_text.empty(), "Subtitle not active");
        auto fonts = OverlayCompositor::ListSystemFonts();
        REQUIRE(!fonts.empty(), "System font list empty");
        comp.Shutdown();

        std::cout << "[PASS] 5. Broadcast CG Overlay Compositor (Rec.709 Alpha Sprite + Clock '" << st.clock_text
                  << "' + Subtitle Bar + " << fonts.size() << " fonts, composite=" << st.last_composite_ms << " ms)\n";
    }

    // ------------------------------------------------------------------------
    // 6. Transfer Safety RPCs: clips.probe_file, clips.check_batch & Disk Telemetry
    // ------------------------------------------------------------------------
#ifdef _WIN32
    {
        EngineConfig cfg;
        cfg.clips_directory = test_dir.string();
        cfg.recordings_directory = (test_dir / "rec").string();
        cfg.state_file = (test_dir / "state6.json").string();
        cfg.backend = "virtual";
        cfg.auto_resume_state = false;

        PlaylistEngine engine(cfg);
        REQUIRE(engine.Initialize(), "Test 6 PlaylistEngine init failed");
        auto hw = CreateVideoIOBackend("virtual");
        std::string err;
        REQUIRE(hw->Initialize(cfg, engine.Pool(), &err), "Test 6 virtual backend init failed");

        // Cue clip1 so we can also verify in_use_cued / safe_to_overwrite=false!
        std::string cid = engine.AddClip(clip1_path, 0, -1, false, &err);
        REQUIRE(!cid.empty(), "Test 6 AddClip failed");
        REQUIRE(engine.CueItem(cid, &err), "Test 6 CueItem failed");

        ControlServer rpc(engine, *hw);
        REQUIRE(rpc.Start("127.0.0.1", 19551), "Test 6 ControlServer Start failed");

        auto call_rpc = [](const std::string& method, const JsonValue& params) -> JsonValue {
            SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
            sockaddr_in addr{};
            addr.sin_family = AF_INET;
            addr.sin_port = htons(19551);
            inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr);
            if (connect(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0) {
                closesocket(s);
                return JsonValue::MakeObject();
            }
            JsonValue req = JsonValue::MakeObject();
            req["id"] = 1;
            req["method"] = method;
            req["params"] = params;
            std::string body = req.Dump(false);
            uint32_t len = static_cast<uint32_t>(body.size());
            uint8_t hdr[4] = {
                static_cast<uint8_t>((len >> 24) & 0xFF),
                static_cast<uint8_t>((len >> 16) & 0xFF),
                static_cast<uint8_t>((len >> 8) & 0xFF),
                static_cast<uint8_t>(len & 0xFF)
            };
            send(s, reinterpret_cast<const char*>(hdr), 4, 0);
            send(s, body.data(), static_cast<int>(body.size()), 0);

            uint8_t rhdr[4]{};
            int got = 0;
            while (got < 4) {
                int n = recv(s, reinterpret_cast<char*>(rhdr) + got, 4 - got, 0);
                if (n <= 0) break;
                got += n;
            }
            uint32_t rlen = (static_cast<uint32_t>(rhdr[0]) << 24) |
                            (static_cast<uint32_t>(rhdr[1]) << 16) |
                            (static_cast<uint32_t>(rhdr[2]) << 8) |
                            static_cast<uint32_t>(rhdr[3]);
            std::string rbody(rlen, '\0');
            uint32_t rgot = 0;
            while (rgot < rlen) {
                int n = recv(s, rbody.data() + rgot, static_cast<int>(rlen - rgot), 0);
                if (n <= 0) break;
                rgot += static_cast<uint32_t>(n);
            }
            closesocket(s);
            JsonValue out;
            JsonValue::Parse(rbody, out, nullptr);
            return out;
        };

        std::string clip1_fn = std::filesystem::path(clip1_path).filename().string();
        std::string clip2_fn = std::filesystem::path(clip2_path).filename().string();

        // 6a. system.get_status disk space telemetry
        JsonValue st_resp = call_rpc("system.get_status", JsonValue::MakeObject());
        REQUIRE(st_resp.Find("ok") && st_resp.Find("ok")->AsBool(false), "system.get_status failed");
        const JsonValue* sys_node = st_resp.Find("result")->Find("system");
        REQUIRE(sys_node && sys_node->Find("clips_disk_total_bytes")->AsInt(0) > 0, "Disk telemetry missing");

        // 6b. clips.probe_file on CUED clip -> valid=true, in_use_cued=true, safe_to_overwrite=false
        JsonValue p1 = JsonValue::MakeObject();
        p1["file_name"] = clip1_fn;
        JsonValue r1 = call_rpc("clips.probe_file", p1);
        REQUIRE(r1.Find("ok")->AsBool(false), "clips.probe_file clip1 failed");
        const JsonValue* res1 = r1.Find("result");
        REQUIRE(res1->Find("exists")->AsBool(false) && res1->Find("valid")->AsBool(false), "clip1 should be valid");
        REQUIRE(res1->Find("in_use_cued")->AsBool(false) && !res1->Find("safe_to_overwrite")->AsBool(true),
                "CUED clip must report safe_to_overwrite=false");

        // 6c. clips.probe_file path traversal guard -> ok=false
        JsonValue p_bad = JsonValue::MakeObject();
        p_bad["file_name"] = "..\\secret.mxf";
        JsonValue r_bad = call_rpc("clips.probe_file", p_bad);
        REQUIRE(!r_bad.Find("ok")->AsBool(true), "Path traversal should be rejected");

        // 6d. clips.check_batch on 2 existing + 1 missing
        JsonValue p_batch = JsonValue::MakeObject();
        JsonValue names = JsonValue::MakeArray();
        names.PushBack(clip1_fn);
        names.PushBack(clip2_fn);
        names.PushBack("nonexistent_clip_xyz.mxf");
        p_batch["file_names"] = std::move(names);
        JsonValue r_batch = call_rpc("clips.check_batch", p_batch);
        REQUIRE(r_batch.Find("ok")->AsBool(false), "clips.check_batch failed");
        const JsonValue* bres = r_batch.Find("result");
        REQUIRE(bres->Find("existing_count")->AsInt(-1) == 2 && bres->Find("missing_count")->AsInt(-1) == 1,
                "clips.check_batch counts mismatch");

        std::cout << "[PASS] 6. Transfer Safety RPCs (clips.probe_file + CUED lock + traversal guard + clips.check_batch + disk telemetry)\n";

        rpc.Stop();
        hw->Shutdown();
        engine.Shutdown();
    }
#endif

    std::filesystem::remove_all(test_dir);
    Logger::Instance().Shutdown();
    std::cout << "=== ALL BROADCAST ENGINE TESTS PASSED ===\n";
    return 0;
}
