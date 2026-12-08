#pragma once

#include "broadcast/core/types.hpp"
#include "broadcast/graphics/html_overlay_shm.hpp"

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace broadcast {

struct LogoOverlayConfig {
    bool enabled = false;
    std::string logo_directory = "D:\\Logo";
    std::string file_path; // Filename inside logo_directory or full path
    int offset_x = 0;
    int offset_y = 0;
    float opacity = 1.0f;
    int fade_ms = 400;
};

struct ClockOverlayConfig {
    bool enabled = false;
    int x = 1660;
    int y = 960;
    std::string font_family = "Segoe UI";
    int font_size = 44;
    bool bold = true;
    std::string format = "HH:mm:ss"; // "HH:mm:ss" | "HH:mm"
    std::string text_color = "#FFFFFF";
    bool box_enabled = true;
    std::string box_color = "#0F172A";
    float box_opacity = 0.78f;
    bool shadow_enabled = true;
    float opacity = 1.0f;
    int fade_ms = 300;
};

struct HtmlOverlayConfig {
    bool enabled = false;
    std::string url; // File path (e.g. D:\Imsakiye\overlay.html) or http(s):// / file:/// URL
    int offset_x = 0;
    int offset_y = 0;
    float opacity = 1.0f;
    int fade_ms = 400;
};

struct BannerOverlayConfig {
    bool enabled = false;
    std::string banner_directory = "D:\\Logo\\banners";
    std::string file_path; // Filename inside banner_directory or full path
    bool loop = false;     // false = play once then auto-hide; true = continuous loop
    int offset_x = 0;
    int offset_y = 0;
    float opacity = 1.0f;
    int fade_ms = 300;
};

struct SubtitleOverlayConfig {
    bool enabled = false;
    std::string text;
    bool scroll_enabled = true; // true = marquee ticker, false = static centered bar
    int scroll_speed = 140;     // pixels per second (40..500)
    int y = 985;                // top Y of bar in 1080p
    int bar_height = 68;        // bar thickness in pixels (28..240)
    std::string bg_color = "#FFFFFF";
    float bg_opacity = 0.95f;
    std::string text_color = "#0F172A";
    std::string font_family = "Segoe UI";
    int font_size = 36;
    bool bold = true;
    float opacity = 1.0f;
    int fade_ms = 300;
};

struct GraphicsConfig {
    LogoOverlayConfig logo;
    BannerOverlayConfig banner;
    SubtitleOverlayConfig subtitle;
    ClockOverlayConfig clock;
    HtmlOverlayConfig html;
    bool show_on_standby = true;
};

struct LogoFileInfo {
    std::string file_name;
    std::string full_path;
    uint64_t size_bytes = 0;
    bool is_animated = false;
};

struct GraphicsStatus {
    bool logo_enabled = false;
    float logo_current_opacity = 0.0f;
    bool logo_loaded = false;
    bool logo_loading = false;
    std::string logo_directory;
    std::string logo_file;
    int logo_frame_count = 0;
    int logo_width = 0;
    int logo_height = 0;
    std::string logo_error;

    bool clock_enabled = false;
    float clock_current_opacity = 0.0f;
    std::string clock_text;

    bool html_enabled = false;
    float html_current_opacity = 0.0f;
    bool html_renderer_running = false;
    bool html_ready = false;
    std::string html_url;
    uint64_t html_frame_seq = 0;
    std::string html_status;

    bool banner_enabled = false;
    float banner_current_opacity = 0.0f;
    bool banner_playing = false;
    std::string banner_directory;
    std::string banner_file;
    bool banner_loop = false;
    int banner_frame_index = 0;
    int banner_total_frames = 0;
    std::string banner_error;

    bool subtitle_enabled = false;
    float subtitle_current_opacity = 0.0f;
    std::string subtitle_text;

    double last_composite_ms = 0.0;
};

// Pre-converted Rec.709 UYVY + Alpha macropixel pair (2 horizontal pixels = 6 bytes).
struct UyvyAlphaPair {
    uint8_t u;
    uint8_t y0;
    uint8_t v;
    uint8_t y1;
    uint8_t a0;
    uint8_t a1;
};

// Cropped even-aligned bounding-box sprite for ultra-fast UYVY alpha compositing.
struct UyvaSprite {
    int x = 0; // Even-aligned X in target frame
    int y = 0;
    int w = 0; // Even-aligned width
    int h = 0;
    std::vector<UyvyAlphaPair> pairs; // size = (w / 2) * h
};

// Real-time broadcast CG compositor (Video -> HTML -> Logo -> Clock)
// Designed for zero-drop 1080i50 25fps operation with isolated HTML rendering.
class OverlayCompositor {
public:
    OverlayCompositor() = default;
    ~OverlayCompositor();

    bool Initialize(const VideoFormatSpec& format, const GraphicsConfig& initial_cfg);
    void Shutdown();

    // Returns true if any layer currently has non-zero visibility (needs compositing).
    bool HasActiveOverlay() const;

    // Composites active layers in-place onto a UYVY_8BIT frame (25fps real-time thread).
    // Safe, allocation-free, lock-free for HTML SHM, microsecond-level overhead.
    void CompositeInPlace(MediaFrame& frame);

    // Configuration & Live Control APIs (called from ControlServer / IPC)
    GraphicsConfig GetConfig() const;
    GraphicsStatus GetStatus() const;

    bool SetLogoConfig(const LogoOverlayConfig& cfg, std::string* error_out = nullptr);
    bool SetBannerConfig(const BannerOverlayConfig& cfg, bool restart_playback = false, std::string* error_out = nullptr);
    bool SetSubtitleConfig(const SubtitleOverlayConfig& cfg, std::string* error_out = nullptr);
    bool SetClockConfig(const ClockOverlayConfig& cfg, std::string* error_out = nullptr);
    bool SetHtmlConfig(const HtmlOverlayConfig& cfg, bool force_reload = false, std::string* error_out = nullptr);
    bool ReloadHtml(std::string* error_out = nullptr);

    std::vector<LogoFileInfo> ListLogos(const std::string& directory_override = "") const;
    std::vector<LogoFileInfo> ListBanners(const std::string& directory_override = "") const;
    static std::vector<std::string> ListSystemFonts();

    // Helper for unit testing & reuse: builds an even-aligned cropped UyvaSprite from RGBA/BGRA.
    static UyvaSprite BuildSpriteFromPixels(const uint8_t* pixels, int width, int height,
                                            int stride_bytes, bool is_bgra, bool premultiplied);
    static void BlendSpriteOntoUyvy(uint8_t* uyvy_dst, int dst_w, int dst_h, size_t dst_stride,
                                    const UyvaSprite& sprite, int offset_x, int offset_y,
                                    uint32_t opacity_256);

private:
    struct LoadedLogoAsset {
        std::string resolved_path;
        int canvas_w = 0;
        int canvas_h = 0;
        std::vector<UyvaSprite> frames;
    };

    void StartLogoLoadAsync(const std::string& resolved_path);
    static std::shared_ptr<LoadedLogoAsset> DecodeLogoFile(const std::string& path,
                                                           int canvas_w, int canvas_h,
                                                           std::string* error_out);

    void UpdateClockSpriteIfNeeded();
    UyvaSprite RenderClockSprite(const ClockOverlayConfig& cfg, const std::string& text) const;

    // Streaming low-RAM banner player (16-frame ring buffer, < 20 MB RAM even for 300 MB .mov files)
    void StartBannerStream(const std::string& resolved_path, bool loop);
    void StopBannerStream();
    void BannerDecodeLoop(std::string resolved_path, bool loop, uint64_t gen);

    // Subtitle / KJ / Scrolling ticker renderer (GDI+ multi-chunk cached strip, unlimited length, < 0.2 ms/frame)
    void UpdateSubtitleSpriteIfNeeded();
    struct SubtitleStrip {
        std::vector<UyvaSprite> chunks;
        int total_width = 0;
        int height = 0;
    };
    SubtitleStrip RenderSubtitleTextStrip(const SubtitleOverlayConfig& cfg) const;
    void CompositeSubtitleLayer(uint8_t* dst, int dst_w, int dst_h, size_t dst_stride,
                                const SubtitleOverlayConfig& cfg, uint32_t opacity_256);

    bool EnsureHtmlShmCreated();
    void DestroyHtmlShm();
    bool LaunchHtmlRendererProcess();
    void StopHtmlRendererProcess();
    void HtmlWatchdogLoop();
    void SendHtmlUrlToShm(const std::string& normalized_url, bool force_reload);
    static std::string NormalizeHtmlUrl(const std::string& raw);
    static std::string ResolveLogoPath(const std::string& dir, const std::string& file);

    VideoFormatSpec format_;
    bool initialized_ = false;
    bool gdiplus_initialized_ = false;
    uintptr_t gdiplus_token_ = 0;

    mutable std::mutex cfg_mutex_;
    GraphicsConfig config_;

    // --- Logo runtime state ---
    mutable std::mutex logo_mutex_;
    std::shared_ptr<LoadedLogoAsset> logo_asset_;
    std::string logo_requested_path_;
    std::string logo_error_;
    std::atomic<bool> logo_loading_{false};
    std::atomic<uint64_t> logo_load_gen_{0};
    std::thread logo_loader_thread_;
    size_t logo_frame_cursor_ = 0;
    float logo_current_opacity_ = 0.0f;

    // --- Banner streaming runtime state (< 20 MB RAM) ---
    mutable std::mutex banner_mutex_;
    std::condition_variable banner_cv_;
    std::deque<UyvaSprite> banner_queue_;
    UyvaSprite banner_static_sprite_;
    UyvaSprite banner_last_frame_;
    bool banner_is_static_ = false;
    bool banner_has_last_frame_ = false;
    bool banner_eof_ = false;
    bool banner_stop_flag_ = false;
    std::string banner_active_path_;
    std::string banner_error_;
    int banner_frame_index_ = 0;
    int banner_total_frames_ = 0;
    std::atomic<uint64_t> banner_gen_{0};
    std::thread banner_thread_;
    float banner_current_opacity_ = 0.0f;

    // --- Subtitle / KJ / Ticker runtime state ---
    mutable std::mutex subtitle_mutex_;
    std::shared_ptr<SubtitleStrip> subtitle_text_strip_;
    int subtitle_text_width_ = 0;
    int subtitle_text_height_ = 0;
    uint64_t subtitle_cfg_revision_ = 1;
    uint64_t subtitle_rendered_revision_ = 0;
    double subtitle_scroll_x_ = 1920.0;
    bool subtitle_draining_ = false;
    int subtitle_drain_copies_ = 0;
    float subtitle_current_opacity_ = 0.0f;

    // --- Clock runtime state ---
    mutable std::mutex clock_mutex_;
    std::shared_ptr<UyvaSprite> clock_sprite_;
    std::string clock_last_text_;
    uint64_t clock_cfg_revision_ = 1;
    uint64_t clock_rendered_revision_ = 0;
    float clock_current_opacity_ = 0.0f;

    // --- HTML runtime state (isolated CEF helper via Shared Memory) ---
    mutable std::mutex html_mutex_;
    std::string html_shm_name_;
    void* html_shm_handle_ = nullptr;
    HtmlOverlayShmBlock* html_shm_ = nullptr;
    void* html_proc_handle_ = nullptr;
    uint32_t html_proc_pid_ = 0;
    std::string html_last_url_;
    std::string html_status_ = "Kapalı";
    float html_current_opacity_ = 0.0f;
    std::atomic<bool> watchdog_running_{false};
    std::thread html_watchdog_thread_;

    // --- Real-time telemetry ---
    std::atomic<bool> any_active_{false};
    std::atomic<double> last_composite_ms_{0.0};
};

} // namespace broadcast
