#pragma once

#include "broadcast/core/types.hpp"
#include "broadcast/graphics/html_overlay_shm.hpp"

#include <atomic>
#include <cstdint>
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
    float opacity = 1.0f;
    int fade_ms = 400;
};

struct GraphicsConfig {
    LogoOverlayConfig logo;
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
    bool SetClockConfig(const ClockOverlayConfig& cfg, std::string* error_out = nullptr);
    bool SetHtmlConfig(const HtmlOverlayConfig& cfg, bool force_reload = false, std::string* error_out = nullptr);
    bool ReloadHtml(std::string* error_out = nullptr);

    std::vector<LogoFileInfo> ListLogos(const std::string& directory_override = "") const;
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
