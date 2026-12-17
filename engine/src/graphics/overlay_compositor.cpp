#include "broadcast/graphics/overlay_compositor.hpp"
#include "broadcast/core/logger.hpp"

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/imgutils.h>
#include <libswscale/swscale.h>
}

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <objidl.h>
#include <gdiplus.h>
#include <psapi.h>
#endif

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <set>
#include <sstream>

namespace broadcast {

namespace {

// Precomputed unpremultiply lookup table: (255 * 256) / a for a in 1..255
const std::array<uint32_t, 256>& UnpremultLut() {
    static const std::array<uint32_t, 256> lut = []() {
        std::array<uint32_t, 256> t{};
        t[0] = 0;
        for (uint32_t a = 1; a < 256; ++a) {
            t[a] = (255u * 256u + (a / 2u)) / a;
        }
        return t;
    }();
    return lut;
}

inline uint8_t ClampY(int v) {
    return static_cast<uint8_t>(v < 16 ? 16 : (v > 235 ? 235 : v));
}

inline uint8_t ClampC(int v) {
    return static_cast<uint8_t>(v < 16 ? 16 : (v > 240 ? 240 : v));
}

// Rec.709 limited-range RGB -> Y (exact integer weights: 47+157+16=220)
inline uint8_t RgbToY709(int r, int g, int b) {
    return ClampY(((47 * r + 157 * g + 16 * b + 128) >> 8) + 16);
}

// Rec.709 limited-range RGB -> Cb (U) (-26-87+113=0 -> neutral gray = exact 128)
inline uint8_t RgbToU709(int r, int g, int b) {
    return ClampC(((-26 * r - 87 * g + 113 * b + 128) >> 8) + 128);
}

// Rec.709 limited-range RGB -> Cr (V) (112-102-10=0 -> neutral gray = exact 128)
inline uint8_t RgbToV709(int r, int g, int b) {
    return ClampC(((112 * r - 102 * g - 10 * b + 128) >> 8) + 128);
}

inline uint8_t BlendByte(uint8_t dst, uint8_t src, uint32_t alpha) {
    // alpha in [0..255]
    return static_cast<uint8_t>((static_cast<uint32_t>(dst) * (255u - alpha) +
                                 static_cast<uint32_t>(src) * alpha + 127u) / 255u);
}

uint64_t EpochMsNow() {
    using namespace std::chrono;
    return static_cast<uint64_t>(duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count());
}

std::string ToLowerAscii(std::string s) {
    for (char& c : s) {
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    }
    return s;
}

bool ParseHexColor(const std::string& hex, uint8_t& r, uint8_t& g, uint8_t& b) {
    std::string s = hex;
    if (!s.empty() && s[0] == '#') s.erase(0, 1);
    if (s.size() != 6) return false;
    unsigned int val = 0;
    if (std::sscanf(s.c_str(), "%x", &val) != 1) return false;
    r = static_cast<uint8_t>((val >> 16) & 0xFF);
    g = static_cast<uint8_t>((val >> 8) & 0xFF);
    b = static_cast<uint8_t>(val & 0xFF);
    return true;
}

#ifdef _WIN32
std::wstring Utf8ToWide(const std::string& utf8) {
    if (utf8.empty()) return {};
    int len = MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, nullptr, 0);
    if (len <= 0) return {};
    std::wstring out(static_cast<size_t>(len - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, out.data(), len);
    return out;
}

std::string WideToUtf8(const std::wstring& wide) {
    if (wide.empty()) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (len <= 0) return {};
    std::string out(static_cast<size_t>(len - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), -1, out.data(), len, nullptr, nullptr);
    return out;
}

std::wstring GetExecutableDirectoryWide() {
    wchar_t buf[MAX_PATH * 2]{};
    DWORD n = GetModuleFileNameW(nullptr, buf, static_cast<DWORD>(std::size(buf)));
    if (n == 0) return L".";
    std::filesystem::path p(buf);
    return p.parent_path().wstring();
}

int CALLBACK EnumFontFamiliesCallback(const LOGFONTW* lf, const TEXTMETRICW*, DWORD, LPARAM lparam) {
    if (!lf || !lparam) return 1;
    if (lf->lfFaceName[0] == L'\0' || lf->lfFaceName[0] == L'@') return 1;
    auto* set_ptr = reinterpret_cast<std::set<std::string>*>(lparam);
    set_ptr->insert(WideToUtf8(lf->lfFaceName));
    return 1;
}

void AddRoundedRectPath(Gdiplus::GraphicsPath& path, float x, float y, float w, float h, float r) {
    float d = r * 2.0f;
    if (d > w) d = w;
    if (d > h) d = h;
    path.AddArc(x, y, d, d, 180.0f, 90.0f);
    path.AddArc(x + w - d, y, d, d, 270.0f, 90.0f);
    path.AddArc(x + w - d, y + h - d, d, d, 0.0f, 90.0f);
    path.AddArc(x, y + h - d, d, d, 90.0f, 90.0f);
    path.CloseFigure();
}
#endif

// Ultra-fast Rec.709 premultiplied BGRA rectangle alpha-blend onto UYVY_8BIT.
// Only touches pixels inside [bbox_x..bbox_x+bbox_w, bbox_y..bbox_y+bbox_h] and skips zero-alpha pairs via 64-bit check.
void BlendPremultBgraRectOntoUyvy(uint8_t* uyvy_dst, int dst_w, int dst_h, size_t dst_stride,
                                  const uint8_t* bgra_src, int src_w, int src_h,
                                  int bbox_x, int bbox_y, int bbox_w, int bbox_h,
                                  int offset_x, int offset_y,
                                  uint32_t opacity_256) {
    if (!uyvy_dst || !bgra_src || bbox_w <= 0 || bbox_h <= 0 || opacity_256 == 0) return;

    int ox = offset_x & ~1;
    int sx0 = std::max(0, bbox_x) & ~1;
    int sy0 = std::max(0, bbox_y);
    int sx1 = std::min(src_w, bbox_x + bbox_w);
    sx1 = (sx1 + 1) & ~1;
    if (sx1 > src_w) sx1 = src_w & ~1;
    int sy1 = std::min(src_h, bbox_y + bbox_h);

    // Clip against destination after applying offset
    if (sx0 + ox < 0) sx0 = (-ox + 1) & ~1;
    if (sx1 + ox > dst_w) sx1 = (dst_w - ox) & ~1;
    if (sy0 + offset_y < 0) sy0 = -offset_y;
    if (sy1 + offset_y > dst_h) sy1 = dst_h - offset_y;
    if (sx0 >= sx1 || sy0 >= sy1) return;

    const auto& inv_a = UnpremultLut();
    const size_t src_stride = static_cast<size_t>(src_w) * 4u;

    for (int y = sy0; y < sy1; ++y) {
        const uint8_t* srow = bgra_src + static_cast<size_t>(y) * src_stride + static_cast<size_t>(sx0) * 4u;
        uint8_t* drow = uyvy_dst + static_cast<size_t>(y + offset_y) * dst_stride + static_cast<size_t>(sx0 + ox) * 2u;

        for (int x = sx0; x < sx1; x += 2, srow += 8, drow += 4) {
            uint64_t two_px = 0;
            std::memcpy(&two_px, srow, 8);
            if ((two_px & 0xFF000000FF000000ULL) == 0ULL) continue;

            uint32_t a0 = srow[3];
            uint32_t a1 = srow[7];

            int r0 = 0, g0 = 0, b0 = 0;
            int r1 = 0, g1 = 0, b1 = 0;

            if (a0 > 0) {
                uint32_t scale = inv_a[a0];
                b0 = std::min(255, static_cast<int>((static_cast<uint32_t>(srow[0]) * scale) >> 8));
                g0 = std::min(255, static_cast<int>((static_cast<uint32_t>(srow[1]) * scale) >> 8));
                r0 = std::min(255, static_cast<int>((static_cast<uint32_t>(srow[2]) * scale) >> 8));
            }
            if (a1 > 0) {
                uint32_t scale = inv_a[a1];
                b1 = std::min(255, static_cast<int>((static_cast<uint32_t>(srow[4]) * scale) >> 8));
                g1 = std::min(255, static_cast<int>((static_cast<uint32_t>(srow[5]) * scale) >> 8));
                r1 = std::min(255, static_cast<int>((static_cast<uint32_t>(srow[6]) * scale) >> 8));
            }

            uint32_t eff_a0 = (a0 * opacity_256 + 128u) >> 8;
            uint32_t eff_a1 = (a1 * opacity_256 + 128u) >> 8;
            if (eff_a0 > 255u) eff_a0 = 255u;
            if (eff_a1 > 255u) eff_a1 = 255u;

            int rc, gc, bc;
            if (a0 > 0 && a1 > 0) {
                rc = (r0 + r1) >> 1;
                gc = (g0 + g1) >> 1;
                bc = (b0 + b1) >> 1;
            } else if (a0 > 0) {
                rc = r0; gc = g0; bc = b0;
            } else {
                rc = r1; gc = g1; bc = b1;
            }

            uint32_t eff_ac = (eff_a0 + eff_a1 + 1u) >> 1;
            drow[0] = BlendByte(drow[0], RgbToU709(rc, gc, bc), eff_ac);
            if (eff_a0 > 0) drow[1] = BlendByte(drow[1], RgbToY709(r0, g0, b0), eff_a0);
            drow[2] = BlendByte(drow[2], RgbToV709(rc, gc, bc), eff_ac);
            if (eff_a1 > 0) drow[3] = BlendByte(drow[3], RgbToY709(r1, g1, b1), eff_a1);
        }
    }
}

} // namespace

// ============================================================================
// Static Sprite Builder & UYVY Alpha Blender
// ============================================================================

UyvaSprite OverlayCompositor::BuildSpriteFromPixels(const uint8_t* pixels, int width, int height,
                                                    int stride_bytes, bool is_bgra, bool premultiplied) {
    UyvaSprite sp;
    if (!pixels || width <= 0 || height <= 0 || stride_bytes < width * 4) return sp;

    // 1. Scan exact non-transparent bounding box (ignore alpha<=2 compression dust)
    constexpr uint8_t kAlphaFloor = 2;
    int min_x = width, min_y = height, max_x = -1, max_y = -1;
    for (int y = 0; y < height; ++y) {
        const uint8_t* row = pixels + static_cast<size_t>(y) * static_cast<size_t>(stride_bytes);
        for (int x = 0; x < width; ++x) {
            if (row[x * 4 + 3] > kAlphaFloor) {
                if (x < min_x) min_x = x;
                if (x > max_x) max_x = x;
                if (y < min_y) min_y = y;
                if (y > max_y) max_y = y;
            }
        }
    }

    if (max_x < min_x || max_y < min_y) {
        return sp; // Fully transparent frame
    }

    // Align bounding box horizontally to even UYVY macropixels
    int x0 = min_x & ~1;
    int x1 = std::min(width, (max_x + 2) & ~1);
    if ((x1 - x0) & 1) {
        if (x1 < width) ++x1;
        else if (x0 > 0) --x0;
    }
    int w = x1 - x0;
    int h = max_y - min_y + 1;
    if (w <= 1 || h <= 0) return sp;
    w &= ~1;

    sp.x = x0;
    sp.y = min_y;
    sp.w = w;
    sp.h = h;
    sp.pairs.resize(static_cast<size_t>(w / 2) * static_cast<size_t>(h));

    const auto& inv_a = UnpremultLut();
    size_t idx = 0;

    for (int y = min_y; y <= max_y; ++y) {
        const uint8_t* row = pixels + static_cast<size_t>(y) * static_cast<size_t>(stride_bytes) +
                             static_cast<size_t>(x0) * 4u;
        for (int x = 0; x < w; x += 2, row += 8) {
            uint8_t a0 = row[3];
            uint8_t a1 = row[7];
            UyvyAlphaPair pair{128, 16, 128, 16, a0, a1};
            if (a0 == 0 && a1 == 0) {
                sp.pairs[idx++] = pair;
                continue;
            }

            auto extract_rgb = [&](const uint8_t* p, uint8_t a, int& r, int& g, int& b) {
                int c0 = p[0], c1 = p[1], c2 = p[2];
                if (is_bgra) { b = c0; g = c1; r = c2; }
                else         { r = c0; g = c1; b = c2; }
                if (premultiplied && a > 0 && a < 255) {
                    uint32_t s = inv_a[a];
                    r = std::min(255, static_cast<int>((static_cast<uint32_t>(r) * s) >> 8));
                    g = std::min(255, static_cast<int>((static_cast<uint32_t>(g) * s) >> 8));
                    b = std::min(255, static_cast<int>((static_cast<uint32_t>(b) * s) >> 8));
                }
            };

            int r0 = 0, g0 = 0, b0 = 0, r1 = 0, g1 = 0, b1 = 0;
            if (a0 > 0) extract_rgb(row, a0, r0, g0, b0);
            if (a1 > 0) extract_rgb(row + 4, a1, r1, g1, b1);

            int rc, gc, bc;
            if (a0 > 0 && a1 > 0) {
                rc = (r0 + r1) >> 1;
                gc = (g0 + g1) >> 1;
                bc = (b0 + b1) >> 1;
            } else if (a0 > 0) {
                rc = r0; gc = g0; bc = b0;
            } else {
                rc = r1; gc = g1; bc = b1;
            }

            pair.u = RgbToU709(rc, gc, bc);
            pair.v = RgbToV709(rc, gc, bc);
            pair.y0 = (a0 > 0) ? RgbToY709(r0, g0, b0) : 16;
            pair.y1 = (a1 > 0) ? RgbToY709(r1, g1, b1) : 16;
            sp.pairs[idx++] = pair;
        }
    }

    return sp;
}

void OverlayCompositor::BlendSpriteOntoUyvy(uint8_t* uyvy_dst, int dst_w, int dst_h, size_t dst_stride,
                                            const UyvaSprite& sprite, int offset_x, int offset_y,
                                            uint32_t opacity_256) {
    if (!uyvy_dst || sprite.pairs.empty() || sprite.w <= 0 || sprite.h <= 0 || opacity_256 == 0) return;

    int base_x = (sprite.x + offset_x) & ~1;
    int base_y = sprite.y + offset_y;

    int src_x0 = 0;
    int dst_x0 = base_x;
    if (dst_x0 < 0) {
        src_x0 = (-dst_x0) & ~1;
        dst_x0 = 0;
    }

    int src_y0 = 0;
    int dst_y0 = base_y;
    if (dst_y0 < 0) {
        src_y0 = -dst_y0;
        dst_y0 = 0;
    }

    int copy_w = std::min(sprite.w - src_x0, dst_w - dst_x0) & ~1;
    int copy_h = std::min(sprite.h - src_y0, dst_h - dst_y0);
    if (copy_w <= 0 || copy_h <= 0) return;

    const int src_pairs_per_row = sprite.w / 2;
    const int pair_x0 = src_x0 / 2;
    const int pair_count = copy_w / 2;

    for (int row = 0; row < copy_h; ++row) {
        const UyvyAlphaPair* sp = sprite.pairs.data() +
                                  static_cast<size_t>(src_y0 + row) * static_cast<size_t>(src_pairs_per_row) +
                                  static_cast<size_t>(pair_x0);
        uint8_t* dp = uyvy_dst + static_cast<size_t>(dst_y0 + row) * dst_stride +
                      static_cast<size_t>(dst_x0) * 2u;

        for (int i = 0; i < pair_count; ++i, ++sp, dp += 4) {
            if (sp->a0 == 0 && sp->a1 == 0) continue;

            uint32_t a0 = (static_cast<uint32_t>(sp->a0) * opacity_256 + 128u) >> 8;
            uint32_t a1 = (static_cast<uint32_t>(sp->a1) * opacity_256 + 128u) >> 8;
            if (a0 > 255u) a0 = 255u;
            if (a1 > 255u) a1 = 255u;

            if (a0 == 255u && a1 == 255u) {
                dp[0] = sp->u;
                dp[1] = sp->y0;
                dp[2] = sp->v;
                dp[3] = sp->y1;
            } else {
                uint32_t ac = (a0 + a1 + 1u) >> 1;
                dp[0] = BlendByte(dp[0], sp->u, ac);
                if (a0 > 0) dp[1] = BlendByte(dp[1], sp->y0, a0);
                dp[2] = BlendByte(dp[2], sp->v, ac);
                if (a1 > 0) dp[3] = BlendByte(dp[3], sp->y1, a1);
            }
        }
    }
}

// ============================================================================
// Lifecycle
// ============================================================================

OverlayCompositor::~OverlayCompositor() {
    Shutdown();
}

bool OverlayCompositor::Initialize(const VideoFormatSpec& format, const GraphicsConfig& initial_cfg) {
    Shutdown();
    format_ = format;
    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        config_ = initial_cfg;
    }

#ifdef _WIN32
    Gdiplus::GdiplusStartupInput gsi;
    ULONG_PTR token = 0;
    if (Gdiplus::GdiplusStartup(&token, &gsi, nullptr) == Gdiplus::Ok) {
        gdiplus_token_ = static_cast<uintptr_t>(token);
        gdiplus_initialized_ = true;
    } else {
        BC_LOG_WARN("Graphics", "GDI+ initialization failed; clock overlay may be unavailable.");
    }
#endif

    initialized_ = true;

    // Pre-load configured logo if file_path is specified
    if (!initial_cfg.logo.file_path.empty()) {
        std::string resolved = ResolveLogoPath(initial_cfg.logo.logo_directory, initial_cfg.logo.file_path);
        if (!resolved.empty()) {
            StartLogoLoadAsync(resolved);
        }
    }

    // Initialize clock / subtitle sprites if enabled
    if (initial_cfg.clock.enabled) {
        UpdateClockSpriteIfNeeded();
    }
    if (initial_cfg.subtitle.enabled && !initial_cfg.subtitle.text.empty()) {
        UpdateSubtitleSpriteIfNeeded();
    }
    if (initial_cfg.banner.enabled && !initial_cfg.banner.file_path.empty()) {
        std::string bpath = ResolveLogoPath(initial_cfg.banner.banner_directory, initial_cfg.banner.file_path);
        if (!bpath.empty()) StartBannerStream(bpath, initial_cfg.banner.loop);
    }

    // Start HTML watchdog thread (manages isolated CEF helper lazily)
    watchdog_running_.store(true, std::memory_order_release);
    html_watchdog_thread_ = std::thread(&OverlayCompositor::HtmlWatchdogLoop, this);

    if (initial_cfg.html.enabled && !initial_cfg.html.url.empty()) {
        std::string err;
        SetHtmlConfig(initial_cfg.html, false, &err);
    }

    bool active = initial_cfg.logo.enabled || initial_cfg.banner.enabled ||
                  initial_cfg.subtitle.enabled || initial_cfg.clock.enabled || initial_cfg.html.enabled;
    any_active_.store(active, std::memory_order_release);

    BC_LOG_INFO("Graphics", "OverlayCompositor initialized (" + format_.StandardName() +
                            ", LogoDir=" + initial_cfg.logo.logo_directory + ")");
    return true;
}

void OverlayCompositor::Shutdown() {
    if (!initialized_) return;
    initialized_ = false;

    watchdog_running_.store(false, std::memory_order_release);
    if (html_watchdog_thread_.joinable()) {
        html_watchdog_thread_.join();
    }

    logo_load_gen_.fetch_add(1, std::memory_order_acq_rel);
    if (logo_loader_thread_.joinable()) {
        logo_loader_thread_.join();
    }

    StopBannerStream();
    StopHtmlRendererProcess();
    DestroyHtmlShm();

    {
        std::lock_guard<std::mutex> lock(logo_mutex_);
        logo_asset_.reset();
    }
    {
        std::lock_guard<std::mutex> lock(subtitle_mutex_);
        subtitle_text_strip_.reset();
        subtitle_draining_ = false;
    }
    {
        std::lock_guard<std::mutex> lock(clock_mutex_);
        clock_sprite_.reset();
    }

#ifdef _WIN32
    if (gdiplus_initialized_) {
        Gdiplus::GdiplusShutdown(static_cast<ULONG_PTR>(gdiplus_token_));
        gdiplus_token_ = 0;
        gdiplus_initialized_ = false;
    }
#endif
    any_active_.store(false, std::memory_order_release);
}

// ============================================================================
// Real-Time 25fps Compositing Entry Point
// ============================================================================

bool OverlayCompositor::HasActiveOverlay() const {
    return any_active_.load(std::memory_order_relaxed);
}

void OverlayCompositor::CompositeInPlace(MediaFrame& frame) {
    if (!initialized_ || frame.format.pixel_format != PixelFormat::UYVY_8BIT) return;
    if (frame.video_data.empty()) return;

    // Never draw CG overlays over Emergency Slate
    if (frame.source == FrameSource::FailsafeSlate) return;

    auto t0 = std::chrono::steady_clock::now();

    GraphicsConfig cfg;
    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        cfg = config_;
    }

    if (!cfg.show_on_standby && (frame.source == FrameSource::FailsafeBars || frame.source == FrameSource::Black)) {
        return;
    }

    const float fps = static_cast<float>(format_.fps_num) / static_cast<float>(std::max(1, format_.fps_den));
    auto step_fade = [fps](float& cur, bool target_on, float target_op, int fade_ms) {
        float goal = target_on ? std::clamp(target_op, 0.0f, 1.0f) : 0.0f;
        if (fade_ms <= 0) {
            cur = goal;
            return;
        }
        float step = 1000.0f / (static_cast<float>(fade_ms) * fps);
        if (cur < goal) cur = std::min(goal, cur + step);
        else if (cur > goal) cur = std::max(goal, cur - step);
    };

    bool subtitle_draining_now = false;
    {
        std::lock_guard<std::mutex> lock(subtitle_mutex_);
        subtitle_draining_now = subtitle_draining_;
    }

    step_fade(html_current_opacity_, cfg.html.enabled, cfg.html.opacity, cfg.html.fade_ms);
    step_fade(banner_current_opacity_, cfg.banner.enabled, cfg.banner.opacity, cfg.banner.fade_ms);
    step_fade(subtitle_current_opacity_, (cfg.subtitle.enabled || subtitle_draining_now) && !cfg.subtitle.text.empty(),
              cfg.subtitle.opacity, cfg.subtitle.fade_ms);
    step_fade(logo_current_opacity_, cfg.logo.enabled, cfg.logo.opacity, cfg.logo.fade_ms);
    step_fade(clock_current_opacity_, cfg.clock.enabled, cfg.clock.opacity, cfg.clock.fade_ms);

    bool still_visible = (html_current_opacity_ > 0.002f) ||
                         (banner_current_opacity_ > 0.002f) ||
                         (subtitle_current_opacity_ > 0.002f) ||
                         (logo_current_opacity_ > 0.002f) ||
                         (clock_current_opacity_ > 0.002f);
    any_active_.store(still_visible || cfg.html.enabled || cfg.banner.enabled ||
                      cfg.subtitle.enabled || subtitle_draining_now || cfg.logo.enabled || cfg.clock.enabled,
                      std::memory_order_release);

    if (!still_visible) {
        last_composite_ms_.store(0.0, std::memory_order_relaxed);
        return;
    }

    uint8_t* dst = frame.video_data.data();
    const int dst_w = frame.format.width;
    const int dst_h = frame.format.height;
    const size_t dst_stride = frame.format.video_line_stride();

    // ------------------------------------------------------------------------
    // Layer 1 (Bottom CG): HTML Overlay (İmsakiye — Lock-Free Shared Memory)
    // ------------------------------------------------------------------------
    if (html_current_opacity_ > 0.002f && html_shm_ != nullptr) {
        if (html_shm_->magic == kHtmlOverlayShmMagic &&
            html_shm_->renderer_ready.load(std::memory_order_acquire) == 1u) {
            uint32_t slot = html_shm_->active_slot.load(std::memory_order_acquire) & 1u;
            const HtmlOverlaySlotMeta& meta = html_shm_->slot_meta[slot];
            if (meta.bbox_w > 0 && meta.bbox_h > 0 && meta.frame_seq > 0) {
                uint32_t op256 = static_cast<uint32_t>(std::lround(html_current_opacity_ * 256.0f));
                BlendPremultBgraRectOntoUyvy(
                    dst, dst_w, dst_h, dst_stride,
                    html_shm_->slots[slot],
                    static_cast<int>(html_shm_->width),
                    static_cast<int>(html_shm_->height),
                    meta.bbox_x, meta.bbox_y, meta.bbox_w, meta.bbox_h,
                    cfg.html.offset_x, cfg.html.offset_y,
                    op256);
            }
        }
    }

    // ------------------------------------------------------------------------
    // Layer 2: Streaming Banner Ad (D:\Logo\banners — < 20 MB RAM ring buffer)
    // ------------------------------------------------------------------------
    if (banner_current_opacity_ > 0.002f) {
        UyvaSprite frame_sp;
        bool have_sp = false;
        bool auto_finished = false;
        {
            std::lock_guard<std::mutex> lock(banner_mutex_);
            if (banner_is_static_) {
                if (!banner_static_sprite_.pairs.empty()) {
                    frame_sp = banner_static_sprite_;
                    have_sp = true;
                }
            } else if (!banner_queue_.empty()) {
                frame_sp = std::move(banner_queue_.front());
                banner_queue_.pop_front();
                banner_last_frame_ = frame_sp;
                banner_has_last_frame_ = true;
                banner_frame_index_++;
                have_sp = true;
                banner_cv_.notify_one();
            } else if (banner_eof_) {
                // Non-looping banner finished playing -> auto-hide cleanly!
                if (!cfg.banner.loop && cfg.banner.enabled) {
                    auto_finished = true;
                }
            } else if (banner_has_last_frame_) {
                frame_sp = banner_last_frame_;
                have_sp = true;
            }
        }
        if (have_sp && !frame_sp.pairs.empty()) {
            uint32_t op256 = static_cast<uint32_t>(std::lround(banner_current_opacity_ * 256.0f));
            BlendSpriteOntoUyvy(dst, dst_w, dst_h, dst_stride, frame_sp,
                                cfg.banner.offset_x, cfg.banner.offset_y, op256);
        }
        if (auto_finished) {
            {
                std::lock_guard<std::mutex> lock(cfg_mutex_);
                config_.banner.enabled = false;
            }
            banner_current_opacity_ = 0.0f;
            BC_LOG_INFO("Graphics", "Banner playback completed (auto-hide): " + cfg.banner.file_path);
        }
    }

    // ------------------------------------------------------------------------
    // Layer 3: Subtitle / KJ / Scrolling Ticker Bar
    // ------------------------------------------------------------------------
    if (subtitle_current_opacity_ > 0.002f && !cfg.subtitle.text.empty()) {
        uint32_t op256 = static_cast<uint32_t>(std::lround(subtitle_current_opacity_ * 256.0f));
        CompositeSubtitleLayer(dst, dst_w, dst_h, dst_stride, cfg.subtitle, op256);
    }

    // ------------------------------------------------------------------------
    // Layer 4: Animated / Static Corner Logo (D:\Logo)
    // ------------------------------------------------------------------------
    if (logo_current_opacity_ > 0.002f) {
        std::shared_ptr<LoadedLogoAsset> asset;
        {
            std::lock_guard<std::mutex> lock(logo_mutex_);
            asset = logo_asset_;
        }
        if (asset && !asset->frames.empty()) {
            const UyvaSprite& sp = asset->frames[logo_frame_cursor_ % asset->frames.size()];
            if (asset->frames.size() > 1) {
                logo_frame_cursor_ = (logo_frame_cursor_ + 1) % asset->frames.size();
            }
            uint32_t op256 = static_cast<uint32_t>(std::lround(logo_current_opacity_ * 256.0f));
            BlendSpriteOntoUyvy(dst, dst_w, dst_h, dst_stride, sp,
                                cfg.logo.offset_x, cfg.logo.offset_y, op256);
        }
    }

    // ------------------------------------------------------------------------
    // Layer 3 (Top CG): Broadcast Clock (1 Hz cached sprite)
    // ------------------------------------------------------------------------
    if (clock_current_opacity_ > 0.002f) {
        UpdateClockSpriteIfNeeded();
        std::shared_ptr<UyvaSprite> sp;
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            sp = clock_sprite_;
        }
        if (sp && !sp->pairs.empty()) {
            uint32_t op256 = static_cast<uint32_t>(std::lround(clock_current_opacity_ * 256.0f));
            BlendSpriteOntoUyvy(dst, dst_w, dst_h, dst_stride, *sp, 0, 0, op256);
        }
    }

    auto t1 = std::chrono::steady_clock::now();
    double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
    last_composite_ms_.store(ms, std::memory_order_relaxed);
}

// ============================================================================
// Configuration & Status Getters
// ============================================================================

GraphicsConfig OverlayCompositor::GetConfig() const {
    std::lock_guard<std::mutex> lock(cfg_mutex_);
    return config_;
}

GraphicsStatus OverlayCompositor::GetStatus() const {
    GraphicsStatus st;
    GraphicsConfig cfg = GetConfig();

    st.logo_enabled = cfg.logo.enabled;
    st.logo_current_opacity = logo_current_opacity_;
    st.logo_directory = cfg.logo.logo_directory;
    st.logo_file = cfg.logo.file_path;
    st.logo_loading = logo_loading_.load(std::memory_order_acquire);
    {
        std::lock_guard<std::mutex> lock(logo_mutex_);
        if (logo_asset_) {
            st.logo_loaded = !logo_asset_->frames.empty();
            st.logo_frame_count = static_cast<int>(logo_asset_->frames.size());
            st.logo_width = logo_asset_->canvas_w;
            st.logo_height = logo_asset_->canvas_h;
        }
        st.logo_error = logo_error_;
    }

    st.clock_enabled = cfg.clock.enabled;
    st.clock_current_opacity = clock_current_opacity_;
    {
        std::lock_guard<std::mutex> lock(clock_mutex_);
        st.clock_text = clock_last_text_;
    }

    st.html_enabled = cfg.html.enabled;
    st.html_current_opacity = html_current_opacity_;
    st.html_url = cfg.html.url;
    {
        std::lock_guard<std::mutex> lock(html_mutex_);
        st.html_renderer_running = (html_proc_handle_ != nullptr);
        if (html_shm_) {
            st.html_ready = (html_shm_->renderer_ready.load(std::memory_order_acquire) == 1u);
            st.html_frame_seq = html_shm_->frame_seq.load(std::memory_order_acquire);
            if (html_shm_->status_text[0] != '\0') {
                st.html_status = html_shm_->status_text;
            } else {
                st.html_status = html_status_;
            }
        } else {
            st.html_status = html_status_;
        }
    }

    st.banner_enabled = cfg.banner.enabled;
    st.banner_current_opacity = banner_current_opacity_;
    st.banner_directory = cfg.banner.banner_directory;
    st.banner_file = cfg.banner.file_path;
    st.banner_loop = cfg.banner.loop;
    {
        std::lock_guard<std::mutex> lock(banner_mutex_);
        st.banner_playing = cfg.banner.enabled && (banner_is_static_ || !banner_eof_);
        st.banner_frame_index = banner_frame_index_;
        st.banner_total_frames = banner_total_frames_;
        st.banner_error = banner_error_;
    }

    st.subtitle_enabled = cfg.subtitle.enabled;
    st.subtitle_current_opacity = subtitle_current_opacity_;
    st.subtitle_text = cfg.subtitle.text;

    st.last_composite_ms = last_composite_ms_.load(std::memory_order_relaxed);
    return st;
}

// ============================================================================
// Logo Layer (FFmpeg Animated MOV + PNG with Alpha)
// ============================================================================

std::string OverlayCompositor::ResolveLogoPath(const std::string& dir, const std::string& file) {
    if (file.empty()) return {};
#ifdef _WIN32
    std::filesystem::path fp(Utf8ToWide(file));
    if (fp.is_absolute()) {
        return WideToUtf8(fp.wstring());
    }
    std::filesystem::path dp(Utf8ToWide(dir.empty() ? "D:\\Logo" : dir));
    return WideToUtf8((dp / fp).wstring());
#else
    std::filesystem::path fp(file);
    if (fp.is_absolute()) return fp.string();
    return (std::filesystem::path(dir) / fp).string();
#endif
}

std::vector<LogoFileInfo> OverlayCompositor::ListLogos(const std::string& directory_override) const {
    std::vector<LogoFileInfo> out;
    std::string dir = directory_override;
    if (dir.empty()) {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        dir = config_.logo.logo_directory;
    }
    if (dir.empty()) dir = "D:\\Logo";

    std::error_code ec;
#ifdef _WIN32
    std::filesystem::path root(Utf8ToWide(dir));
#else
    std::filesystem::path root(dir);
#endif
    if (!std::filesystem::exists(root, ec) || !std::filesystem::is_directory(root, ec)) {
        return out;
    }

    static const std::set<std::string> kAnimExts = {".mov", ".webm", ".gif", ".mkv", ".avi", ".mp4"};
    static const std::set<std::string> kStaticExts = {".png", ".tga", ".webp", ".bmp", ".tif", ".tiff"};

    for (const auto& entry : std::filesystem::directory_iterator(root, ec)) {
        if (!entry.is_regular_file(ec)) continue;
#ifdef _WIN32
        std::string name = WideToUtf8(entry.path().filename().wstring());
        std::string full = WideToUtf8(entry.path().wstring());
        std::string ext = ToLowerAscii(WideToUtf8(entry.path().extension().wstring()));
#else
        std::string name = entry.path().filename().string();
        std::string full = entry.path().string();
        std::string ext = ToLowerAscii(entry.path().extension().string());
#endif
        bool is_anim = kAnimExts.count(ext) > 0;
        bool is_stat = kStaticExts.count(ext) > 0;
        if (!is_anim && !is_stat) continue;

        LogoFileInfo info;
        info.file_name = name;
        info.full_path = full;
        info.size_bytes = entry.file_size(ec);
        info.is_animated = is_anim;
        out.push_back(std::move(info));
    }

    std::sort(out.begin(), out.end(), [](const LogoFileInfo& a, const LogoFileInfo& b) {
        return ToLowerAscii(a.file_name) < ToLowerAscii(b.file_name);
    });
    return out;
}

bool OverlayCompositor::SetLogoConfig(const LogoOverlayConfig& cfg, std::string* error_out) {
    LogoOverlayConfig clean = cfg;
    if (clean.logo_directory.empty()) clean.logo_directory = "D:\\Logo";
    clean.opacity = std::clamp(clean.opacity, 0.0f, 1.0f);
    clean.fade_ms = std::clamp(clean.fade_ms, 0, 5000);

    std::string resolved = ResolveLogoPath(clean.logo_directory, clean.file_path);
    bool need_load = false;
    {
        std::lock_guard<std::mutex> lock(logo_mutex_);
        if (!resolved.empty() && resolved != logo_requested_path_) {
            need_load = true;
        }
    }

    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        config_.logo = clean;
    }

    if (need_load) {
        StartLogoLoadAsync(resolved);
    }

    if (clean.enabled) {
        any_active_.store(true, std::memory_order_release);
    }

    BC_LOG_INFO("Graphics", std::string("Logo ") + (clean.enabled ? "ON-AIR" : "OFF") +
                            " file=" + (clean.file_path.empty() ? "(none)" : clean.file_path) +
                            " offset=" + std::to_string(clean.offset_x) + "," + std::to_string(clean.offset_y));
    (void)error_out;
    return true;
}

void OverlayCompositor::StartLogoLoadAsync(const std::string& resolved_path) {
    uint64_t gen = logo_load_gen_.fetch_add(1, std::memory_order_acq_rel) + 1;
    if (logo_loader_thread_.joinable()) {
        logo_loader_thread_.join();
    }
    {
        std::lock_guard<std::mutex> lock(logo_mutex_);
        logo_requested_path_ = resolved_path;
        logo_error_.clear();
    }
    logo_loading_.store(true, std::memory_order_release);

    const int cw = format_.width;
    const int ch = format_.height;

    logo_loader_thread_ = std::thread([this, resolved_path, gen, cw, ch]() {
#ifdef _WIN32
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
#endif
        std::string err;
        auto asset = DecodeLogoFile(resolved_path, cw, ch, &err);
        if (gen != logo_load_gen_.load(std::memory_order_acquire)) {
            return; // Superseded by a newer selection
        }
        std::shared_ptr<LoadedLogoAsset> old_asset;
        {
            std::lock_guard<std::mutex> lock(logo_mutex_);
            if (asset && !asset->frames.empty()) {
                old_asset = std::move(logo_asset_);
                logo_asset_ = std::move(asset);
                logo_frame_cursor_ = 0;
                logo_error_.clear();
            } else {
                logo_error_ = err.empty() ? "Logo dosyası çözülemedi" : err;
                BC_LOG_WARN("Graphics", "Logo load failed (" + resolved_path + "): " + logo_error_);
            }
            logo_loading_.store(false, std::memory_order_release);
        }
        // Destroy previous animated .mov sprite buffer OUTSIDE logo_mutex_ (zero SDI 1 stall/drops!)
        old_asset.reset();
    });
}

std::shared_ptr<OverlayCompositor::LoadedLogoAsset> OverlayCompositor::DecodeLogoFile(
    const std::string& path, int canvas_w, int canvas_h, std::string* error_out) {

    std::error_code ec;
#ifdef _WIN32
    if (!std::filesystem::exists(Utf8ToWide(path), ec)) {
#else
    if (!std::filesystem::exists(path, ec)) {
#endif
        if (error_out) *error_out = "Dosya bulunamadı: " + path;
        return nullptr;
    }

    AVFormatContext* fmt_ctx = nullptr;
    if (avformat_open_input(&fmt_ctx, path.c_str(), nullptr, nullptr) < 0) {
        if (error_out) *error_out = "FFmpeg dosyayı açamadı: " + path;
        return nullptr;
    }

    auto cleanup_fmt = [&]() {
        if (fmt_ctx) avformat_close_input(&fmt_ctx);
    };

    if (avformat_find_stream_info(fmt_ctx, nullptr) < 0) {
        cleanup_fmt();
        if (error_out) *error_out = "Stream bilgisi okunamadı";
        return nullptr;
    }

    int vstream = av_find_best_stream(fmt_ctx, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (vstream < 0) {
        cleanup_fmt();
        if (error_out) *error_out = "Dosyada video/görüntü akışı yok";
        return nullptr;
    }

    const AVStream* st = fmt_ctx->streams[vstream];
    const AVCodec* dec = avcodec_find_decoder(st->codecpar->codec_id);
    if (!dec) {
        cleanup_fmt();
        if (error_out) *error_out = "Desteklenmeyen logo codec'i";
        return nullptr;
    }

    AVCodecContext* dec_ctx = avcodec_alloc_context3(dec);
    if (!dec_ctx || avcodec_parameters_to_context(dec_ctx, st->codecpar) < 0 ||
        avcodec_open2(dec_ctx, dec, nullptr) < 0) {
        if (dec_ctx) avcodec_free_context(&dec_ctx);
        cleanup_fmt();
        if (error_out) *error_out = "Logo decoder başlatılamadı";
        return nullptr;
    }

    // Keep native dimensions if <= canvas, scale down only if larger than canvas
    int out_w = dec_ctx->width;
    int out_h = dec_ctx->height;
    if (out_w > canvas_w || out_h > canvas_h) {
        out_w = canvas_w;
        out_h = canvas_h;
    }

    SwsContext* sws = nullptr;
    AVPacket* pkt = av_packet_alloc();
    AVFrame* frame = av_frame_alloc();
    std::vector<uint8_t> rgba_buf(static_cast<size_t>(out_w) * static_cast<size_t>(out_h) * 4u);

    auto asset = std::make_shared<LoadedLogoAsset>();
    asset->resolved_path = path;
    asset->canvas_w = out_w;
    asset->canvas_h = out_h;

    constexpr size_t kMaxFrames = 750;            // Up to 30 seconds @ 25fps
    constexpr size_t kMaxBytes = 180u * 1024u * 1024u; // 180 MB RAM cap
    size_t total_bytes = 0;

    auto consume_frame = [&](AVFrame* f) -> bool {
        if (asset->frames.size() >= kMaxFrames || total_bytes >= kMaxBytes) return false;
        AVPixelFormat src_fmt = static_cast<AVPixelFormat>(f->format);
        if (!sws) {
            sws = sws_getContext(f->width, f->height, src_fmt,
                                 out_w, out_h, AV_PIX_FMT_RGBA,
                                 SWS_BICUBIC, nullptr, nullptr, nullptr);
            if (!sws) return false;
        }
        uint8_t* dst_planes[4] = {rgba_buf.data(), nullptr, nullptr, nullptr};
        int dst_lines[4] = {out_w * 4, 0, 0, 0};
        sws_scale(sws, f->data, f->linesize, 0, f->height, dst_planes, dst_lines);

        UyvaSprite sp = BuildSpriteFromPixels(rgba_buf.data(), out_w, out_h, out_w * 4, false, false);
        total_bytes += sp.pairs.size() * sizeof(UyvyAlphaPair);
        asset->frames.push_back(std::move(sp));
        return true;
    };

    bool limit_hit = false;
    while (!limit_hit && av_read_frame(fmt_ctx, pkt) >= 0) {
        if (pkt->stream_index == vstream) {
            if (avcodec_send_packet(dec_ctx, pkt) == 0) {
                while (avcodec_receive_frame(dec_ctx, frame) == 0) {
                    if (!consume_frame(frame)) {
                        limit_hit = true;
                        break;
                    }
                    av_frame_unref(frame);
                }
            }
        }
        av_packet_unref(pkt);
    }

    if (!limit_hit) {
        avcodec_send_packet(dec_ctx, nullptr);
        while (avcodec_receive_frame(dec_ctx, frame) == 0) {
            if (!consume_frame(frame)) break;
            av_frame_unref(frame);
        }
    }

    if (sws) sws_freeContext(sws);
    av_frame_free(&frame);
    av_packet_free(&pkt);
    avcodec_free_context(&dec_ctx);
    cleanup_fmt();

    if (asset->frames.empty()) {
        if (error_out) *error_out = "Logo dosyasından geçerli kare okunamadı";
        return nullptr;
    }

    double mb = static_cast<double>(total_bytes) / (1024.0 * 1024.0);
    char buf[128];
    std::snprintf(buf, sizeof(buf), "%.1f", mb);
    BC_LOG_INFO("Graphics", "Logo hazır: " + path + " (" + std::to_string(asset->frames.size()) +
                            " kare, " + std::to_string(out_w) + "x" + std::to_string(out_h) +
                            ", bellek=" + std::string(buf) + " MB)");
    return asset;
}

// ============================================================================
// Clock Layer (Windows GDI+ Antialiased Text + Optional Rounded Pill Box)
// ============================================================================

bool OverlayCompositor::SetClockConfig(const ClockOverlayConfig& cfg, std::string* error_out) {
    ClockOverlayConfig clean = cfg;
    clean.x = std::clamp(clean.x, 0, std::max(0, format_.width - 20));
    clean.y = std::clamp(clean.y, 0, std::max(0, format_.height - 20));
    clean.font_size = std::clamp(clean.font_size, 14, 200);
    if (clean.font_family.empty()) clean.font_family = "Segoe UI";
    if (clean.format != "HH:mm" && clean.format != "HH:mm:ss") clean.format = "HH:mm:ss";
    clean.box_opacity = std::clamp(clean.box_opacity, 0.0f, 1.0f);
    clean.opacity = std::clamp(clean.opacity, 0.0f, 1.0f);
    clean.fade_ms = std::clamp(clean.fade_ms, 0, 5000);

    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        config_.clock = clean;
    }
    {
        std::lock_guard<std::mutex> lock(clock_mutex_);
        clock_cfg_revision_++;
    }

    if (clean.enabled) {
        any_active_.store(true, std::memory_order_release);
    }

    BC_LOG_INFO("Graphics", std::string("Clock ") + (clean.enabled ? "ON-AIR" : "OFF") +
                            " pos=" + std::to_string(clean.x) + "," + std::to_string(clean.y) +
                            " font=" + clean.font_family + " " + std::to_string(clean.font_size) + "px");
    (void)error_out;
    return true;
}

void OverlayCompositor::UpdateClockSpriteIfNeeded() {
    ClockOverlayConfig cfg;
    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        cfg = config_.clock;
    }

    std::time_t now = std::time(nullptr);
    std::tm tm_local{};
#ifdef _WIN32
    localtime_s(&tm_local, &now);
#else
    localtime_r(&now, &tm_local);
#endif
    char tbuf[32]{};
    if (cfg.format == "HH:mm") {
        std::snprintf(tbuf, sizeof(tbuf), "%02d:%02d", tm_local.tm_hour, tm_local.tm_min);
    } else {
        std::snprintf(tbuf, sizeof(tbuf), "%02d:%02d:%02d", tm_local.tm_hour, tm_local.tm_min, tm_local.tm_sec);
    }
    std::string text(tbuf);

    uint64_t rev = 0;
    {
        std::lock_guard<std::mutex> lock(clock_mutex_);
        rev = clock_cfg_revision_;
        if (text == clock_last_text_ && rev == clock_rendered_revision_ && clock_sprite_) {
            return; // Already cached for this second & config!
        }
    }

    UyvaSprite sp = RenderClockSprite(cfg, text);
    auto ptr = std::make_shared<UyvaSprite>(std::move(sp));
    {
        std::lock_guard<std::mutex> lock(clock_mutex_);
        clock_sprite_ = std::move(ptr);
        clock_last_text_ = std::move(text);
        clock_rendered_revision_ = rev;
    }
}

UyvaSprite OverlayCompositor::RenderClockSprite(const ClockOverlayConfig& cfg, const std::string& text) const {
    UyvaSprite out;
#ifdef _WIN32
    if (!gdiplus_initialized_ || text.empty()) return out;

    std::wstring wfont = Utf8ToWide(cfg.font_family);
    std::wstring wtext = Utf8ToWide(text);

    Gdiplus::FontFamily family(wfont.c_str());
    const Gdiplus::FontFamily* use_family = family.IsAvailable()
                                                ? &family
                                                : Gdiplus::FontFamily::GenericSansSerif();
    int style = cfg.bold ? Gdiplus::FontStyleBold : Gdiplus::FontStyleRegular;
    Gdiplus::Font font(use_family, static_cast<Gdiplus::REAL>(cfg.font_size), style, Gdiplus::UnitPixel);

    // Measure text bounding box using a tiny scratch bitmap
    Gdiplus::Bitmap scratch(16, 16, PixelFormat32bppPARGB);
    Gdiplus::Graphics mg(&scratch);
    mg.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);

    Gdiplus::StringFormat sf(Gdiplus::StringFormat::GenericTypographic());
    sf.SetFormatFlags(Gdiplus::StringFormatFlagsMeasureTrailingSpaces | Gdiplus::StringFormatFlagsNoWrap);

    Gdiplus::RectF bounds;
    mg.MeasureString(wtext.c_str(), -1, &font, Gdiplus::PointF(0.0f, 0.0f), &sf, &bounds);

    const float pad_x = cfg.box_enabled ? std::max(14.0f, cfg.font_size * 0.36f) : 8.0f;
    const float pad_y = cfg.box_enabled ? std::max(8.0f, cfg.font_size * 0.20f) : 6.0f;
    int bmp_w = std::clamp(static_cast<int>(std::ceil(bounds.Width + pad_x * 2.0f + 8.0f)), 32, format_.width);
    int bmp_h = std::clamp(static_cast<int>(std::ceil(bounds.Height + pad_y * 2.0f + 8.0f)), 24, format_.height);
    bmp_w = (bmp_w + 1) & ~1;

    Gdiplus::Bitmap bmp(bmp_w, bmp_h, PixelFormat32bppPARGB);
    Gdiplus::Graphics g(&bmp);
    g.SetSmoothingMode(Gdiplus::SmoothingModeHighQuality);
    g.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);
    g.Clear(Gdiplus::Color(0, 0, 0, 0));

    if (cfg.box_enabled && cfg.box_opacity > 0.01f) {
        uint8_t br = 15, bg = 23, bb = 42;
        ParseHexColor(cfg.box_color, br, bg, bb);
        uint8_t ba = static_cast<uint8_t>(std::clamp(std::lround(cfg.box_opacity * 255.0f), 0L, 255L));

        Gdiplus::GraphicsPath path;
        float radius = std::min(12.0f, static_cast<float>(bmp_h) * 0.25f);
        AddRoundedRectPath(path, 1.0f, 1.0f, static_cast<float>(bmp_w - 2), static_cast<float>(bmp_h - 2), radius);

        Gdiplus::SolidBrush box_brush(Gdiplus::Color(ba, br, bg, bb));
        g.FillPath(&box_brush, &path);

        Gdiplus::Pen border_pen(Gdiplus::Color(static_cast<uint8_t>(ba / 3), 255, 255, 255), 1.0f);
        g.DrawPath(&border_pen, &path);
    }

    float tx = (static_cast<float>(bmp_w) - bounds.Width) * 0.5f;
    float ty = (static_cast<float>(bmp_h) - bounds.Height) * 0.5f;

    if (cfg.shadow_enabled) {
        float off = std::max(2.0f, cfg.font_size * 0.055f);
        Gdiplus::SolidBrush shadow_brush(Gdiplus::Color(185, 0, 0, 0));
        g.DrawString(wtext.c_str(), -1, &font, Gdiplus::PointF(tx + off, ty + off), &sf, &shadow_brush);
    }

    uint8_t tr = 255, tg = 255, tb = 255;
    ParseHexColor(cfg.text_color, tr, tg, tb);
    Gdiplus::SolidBrush text_brush(Gdiplus::Color(255, tr, tg, tb));
    g.DrawString(wtext.c_str(), -1, &font, Gdiplus::PointF(tx, ty), &sf, &text_brush);

    Gdiplus::Rect lock_rect(0, 0, bmp_w, bmp_h);
    Gdiplus::BitmapData bdata{};
    if (bmp.LockBits(&lock_rect, Gdiplus::ImageLockModeRead, PixelFormat32bppPARGB, &bdata) == Gdiplus::Ok) {
        out = BuildSpriteFromPixels(reinterpret_cast<const uint8_t*>(bdata.Scan0),
                                    bmp_w, bmp_h, bdata.Stride, true, true);
        bmp.UnlockBits(&bdata);
        out.x = (std::clamp(cfg.x, 0, std::max(0, format_.width - out.w)) + out.x) & ~1;
        out.y = std::clamp(cfg.y, 0, std::max(0, format_.height - out.h)) + out.y;
    }
#endif
    return out;
}

std::vector<std::string> OverlayCompositor::ListSystemFonts() {
    std::set<std::string> fonts;
#ifdef _WIN32
    HDC hdc = GetDC(nullptr);
    if (hdc) {
        LOGFONTW lf{};
        lf.lfCharSet = DEFAULT_CHARSET;
        EnumFontFamiliesExW(hdc, &lf, EnumFontFamiliesCallback, reinterpret_cast<LPARAM>(&fonts), 0);
        ReleaseDC(nullptr, hdc);
    }
#endif
    if (fonts.empty()) {
        fonts.insert({"Segoe UI", "Arial", "Consolas", "Tahoma", "Verdana"});
    }
    return std::vector<std::string>(fonts.begin(), fonts.end());
}

// ============================================================================
// HTML Overlay Layer (Isolated CEF OSR Subprocess via Double-Buffered SHM)
// ============================================================================

std::string OverlayCompositor::NormalizeHtmlUrl(const std::string& raw) {
    std::string s = raw;
    // Trim whitespace & surrounding quotes
    while (!s.empty() && (s.front() == ' ' || s.front() == '"' || s.front() == '\'')) s.erase(0, 1);
    while (!s.empty() && (s.back() == ' ' || s.back() == '"' || s.back() == '\'')) s.pop_back();
    if (s.empty()) return {};

    std::string low = ToLowerAscii(s);
    if (low.rfind("http://", 0) == 0 || low.rfind("https://", 0) == 0 || low.rfind("file://", 0) == 0) {
        return s;
    }

    // Local Windows file path (e.g. D:\Imsakiye\overlay.html -> file:///D:/Imsakiye/overlay.html)
    std::string slash = s;
    std::replace(slash.begin(), slash.end(), '\\', '/');
    std::string encoded = "file:///";
    for (unsigned char c : slash) {
        if (c == ' ') encoded += "%20";
        else if (c == '#') encoded += "%23";
        else encoded.push_back(static_cast<char>(c));
    }
    return encoded;
}

bool OverlayCompositor::EnsureHtmlShmCreated() {
#ifdef _WIN32
    if (html_shm_) return true;

    SECURITY_DESCRIPTOR sd{};
    InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION);
    SetSecurityDescriptorDacl(&sd, TRUE, nullptr, FALSE);
    SECURITY_ATTRIBUTES sa{sizeof(SECURITY_ATTRIBUTES), &sd, FALSE};

    const DWORD hi = static_cast<DWORD>((sizeof(HtmlOverlayShmBlock) >> 32) & 0xFFFFFFFFULL);
    const DWORD lo = static_cast<DWORD>(sizeof(HtmlOverlayShmBlock) & 0xFFFFFFFFULL);

    const std::string pid_suffix = "_" + std::to_string(GetCurrentProcessId());
    std::string shm_name = "Global\\BroadcastEngine_HtmlOverlay_v1" + pid_suffix;
    HANDLE h = CreateFileMappingA(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, hi, lo, shm_name.c_str());
    if (!h) {
        shm_name = "Local\\BroadcastEngine_HtmlOverlay_v1" + pid_suffix;
        h = CreateFileMappingA(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, hi, lo, shm_name.c_str());
    }
    if (!h) {
        html_status_ = "SHM oluşturulamadı";
        BC_LOG_ERROR("Graphics", "Failed to create HTML overlay Shared Memory.");
        return false;
    }

    void* view = MapViewOfFile(h, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(HtmlOverlayShmBlock));
    if (!view) {
        CloseHandle(h);
        html_status_ = "SHM haritalanamadı";
        return false;
    }

    std::memset(view, 0, sizeof(HtmlOverlayShmBlock));
    auto* blk = reinterpret_cast<HtmlOverlayShmBlock*>(view);
    blk->magic = kHtmlOverlayShmMagic;
    blk->version = kHtmlOverlayShmVersion;
    blk->width = static_cast<uint32_t>(std::min(format_.width, kHtmlOverlayMaxWidth));
    blk->height = static_cast<uint32_t>(std::min(format_.height, kHtmlOverlayMaxHeight));
    blk->fps = static_cast<uint32_t>(std::max(1, format_.fps_num / std::max(1, format_.fps_den)));
    blk->parent_pid = GetCurrentProcessId();

    html_shm_handle_ = h;
    html_shm_ = blk;
    html_shm_name_ = shm_name;
    return true;
#else
    return false;
#endif
}

void OverlayCompositor::DestroyHtmlShm() {
#ifdef _WIN32
    if (html_shm_) {
        UnmapViewOfFile(html_shm_);
        html_shm_ = nullptr;
    }
    if (html_shm_handle_) {
        CloseHandle(static_cast<HANDLE>(html_shm_handle_));
        html_shm_handle_ = nullptr;
    }
#endif
}

bool OverlayCompositor::LaunchHtmlRendererProcess() {
#ifdef _WIN32
    if (html_proc_handle_) {
        DWORD exit_code = 0;
        if (GetExitCodeProcess(static_cast<HANDLE>(html_proc_handle_), &exit_code) &&
            exit_code == STILL_ACTIVE) {
            return true;
        }
        CloseHandle(static_cast<HANDLE>(html_proc_handle_));
        html_proc_handle_ = nullptr;
        html_proc_pid_ = 0;
    }

    if (!EnsureHtmlShmCreated()) return false;

    std::wstring exe_dir = GetExecutableDirectoryWide();
    std::filesystem::path helper_path = std::filesystem::path(exe_dir) / L"cef" / L"BroadcastHtmlRenderer.exe";
    std::error_code ec;
    if (!std::filesystem::exists(helper_path, ec)) {
        helper_path = std::filesystem::path(exe_dir) / L"BroadcastHtmlRenderer.exe";
    }
    if (!std::filesystem::exists(helper_path, ec)) {
        html_status_ = "cef\\BroadcastHtmlRenderer.exe bulunamadı";
        BC_LOG_WARN("Graphics", "HTML renderer executable not found: " + WideToUtf8(helper_path.wstring()));
        return false;
    }
    std::wstring helper_dir = helper_path.parent_path().wstring();

    html_shm_->shutdown_flag.store(0, std::memory_order_release);
    html_shm_->renderer_ready.store(0, std::memory_order_release);
    html_shm_->heartbeat_ms.store(EpochMsNow(), std::memory_order_release);

    std::wstring cmd = L"\"" + helper_path.wstring() + L"\" --shm=" + Utf8ToWide(html_shm_name_);
    std::vector<wchar_t> cmd_buf(cmd.begin(), cmd.end());
    cmd_buf.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;

    PROCESS_INFORMATION pi{};
    BOOL ok = CreateProcessW(
        helper_path.c_str(),
        cmd_buf.data(),
        nullptr,
        nullptr,
        FALSE,
        CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
        nullptr,
        helper_dir.c_str(),
        &si,
        &pi);

    if (!ok) {
        html_status_ = "CEF süreç başlatma hatası (err=" + std::to_string(GetLastError()) + ")";
        BC_LOG_ERROR("Graphics", "Failed to launch BroadcastHtmlRenderer.exe: " + html_status_);
        return false;
    }

    CloseHandle(pi.hThread);
    html_proc_handle_ = pi.hProcess;
    html_proc_pid_ = pi.dwProcessId;
    html_status_ = "CEF Başlatılıyor...";
    BC_LOG_INFO("Graphics", "Launched isolated CEF HTML renderer PID=" + std::to_string(html_proc_pid_));
    return true;
#else
    return false;
#endif
}

void OverlayCompositor::StopHtmlRendererProcess() {
#ifdef _WIN32
    std::lock_guard<std::mutex> lock(html_mutex_);
    if (html_shm_) {
        html_shm_->shutdown_flag.store(1, std::memory_order_release);
    }
    if (html_proc_handle_) {
        HANDLE hp = static_cast<HANDLE>(html_proc_handle_);
        if (WaitForSingleObject(hp, 2500) == WAIT_TIMEOUT) {
            TerminateProcess(hp, 0);
        }
        CloseHandle(hp);
        html_proc_handle_ = nullptr;
        html_proc_pid_ = 0;
    }
    html_status_ = "Kapalı";
#endif
}

void OverlayCompositor::SendHtmlUrlToShm(const std::string& normalized_url, bool force_reload) {
    if (!html_shm_) return;
    if (normalized_url != html_last_url_) {
        std::memset(html_shm_->url, 0, sizeof(html_shm_->url));
        std::strncpy(html_shm_->url, normalized_url.c_str(), sizeof(html_shm_->url) - 1);
        html_last_url_ = normalized_url;
        html_shm_->url_seq.fetch_add(1, std::memory_order_acq_rel);
    } else if (force_reload) {
        html_shm_->reload_seq.fetch_add(1, std::memory_order_acq_rel);
    }
}

bool OverlayCompositor::SetHtmlConfig(const HtmlOverlayConfig& cfg, bool force_reload, std::string* error_out) {
    HtmlOverlayConfig clean = cfg;
    clean.opacity = std::clamp(clean.opacity, 0.0f, 1.0f);
    clean.fade_ms = std::clamp(clean.fade_ms, 0, 5000);

    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        config_.html = clean;
    }

    std::string norm_url = NormalizeHtmlUrl(clean.url);

    if (clean.enabled && !norm_url.empty()) {
        any_active_.store(true, std::memory_order_release);
        std::lock_guard<std::mutex> lock(html_mutex_);
        if (!EnsureHtmlShmCreated()) {
            if (error_out) *error_out = html_status_;
            return false;
        }
        SendHtmlUrlToShm(norm_url, force_reload);
        if (!LaunchHtmlRendererProcess()) {
            if (error_out) *error_out = html_status_;
            return false;
        }
    } else if (!norm_url.empty() && force_reload) {
        std::lock_guard<std::mutex> lock(html_mutex_);
        if (html_shm_) {
            SendHtmlUrlToShm(norm_url, true);
        }
    }

    BC_LOG_INFO("Graphics", std::string("HTML Overlay ") + (clean.enabled ? "ON-AIR" : "OFF") +
                            " url=" + (norm_url.empty() ? "(none)" : norm_url));
    return true;
}

bool OverlayCompositor::ReloadHtml(std::string* error_out) {
    HtmlOverlayConfig cfg = GetConfig().html;
    if (cfg.url.empty()) {
        if (error_out) *error_out = "HTML adresi boş";
        return false;
    }
    std::lock_guard<std::mutex> lock(html_mutex_);
    if (!EnsureHtmlShmCreated()) {
        if (error_out) *error_out = html_status_;
        return false;
    }
    SendHtmlUrlToShm(NormalizeHtmlUrl(cfg.url), true);
    if (!LaunchHtmlRendererProcess()) {
        if (error_out) *error_out = html_status_;
        return false;
    }
    BC_LOG_INFO("Graphics", "HTML Overlay reload triggered.");
    return true;
}

void OverlayCompositor::HtmlWatchdogLoop() {
#ifdef _WIN32
    int restart_cooldown = 0;
    while (watchdog_running_.load(std::memory_order_acquire)) {
        for (int i = 0; i < 10 && watchdog_running_.load(std::memory_order_acquire); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        if (!watchdog_running_.load(std::memory_order_acquire)) break;

        HtmlOverlayConfig cfg = GetConfig().html;
        if (!cfg.enabled || cfg.url.empty()) {
            restart_cooldown = 0;
            continue;
        }

        if (restart_cooldown > 0) {
            --restart_cooldown;
            continue;
        }

        std::lock_guard<std::mutex> lock(html_mutex_);
        bool alive = false;
        if (html_proc_handle_) {
            DWORD code = 0;
            alive = GetExitCodeProcess(static_cast<HANDLE>(html_proc_handle_), &code) && (code == STILL_ACTIVE);
        }

        // 7/24 Resilience: detect hung Chromium (>15s no heartbeat) or excessive RAM (>1536 MB)
        if (alive && html_shm_) {
            uint64_t hb = html_shm_->heartbeat_ms.load(std::memory_order_acquire);
            uint64_t now_ms = EpochMsNow();
            bool hung = (hb > 0 && now_ms > hb && (now_ms - hb) > 15000ULL);
            bool oom_risk = false;
            PROCESS_MEMORY_COUNTERS_EX pmc{};
            if (GetProcessMemoryInfo(static_cast<HANDLE>(html_proc_handle_),
                                     reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pmc), sizeof(pmc))) {
                double mb = static_cast<double>(pmc.WorkingSetSize) / (1024.0 * 1024.0);
                if (mb > 1536.0) oom_risk = true;
            }
            if (hung || oom_risk) {
                BC_LOG_WARN("Graphics", std::string("HTML CEF watchdog recycle triggered (") +
                                        (hung ? "heartbeat timeout >15s" : "RAM >1536 MB") +
                                        ") — zero SDI impact, restarting cleanly...");
                TerminateProcess(static_cast<HANDLE>(html_proc_handle_), 0);
                CloseHandle(static_cast<HANDLE>(html_proc_handle_));
                html_proc_handle_ = nullptr;
                html_proc_pid_ = 0;
                alive = false;
            }
        }

        if (!alive) {
            BC_LOG_WARN("Graphics", "HTML CEF renderer process not active while enabled — auto-restarting...");
            if (EnsureHtmlShmCreated()) {
                SendHtmlUrlToShm(NormalizeHtmlUrl(cfg.url), false);
                LaunchHtmlRendererProcess();
            }
            restart_cooldown = 4; // 4-second backoff
        }
    }
#endif
}

// ============================================================================
// Streaming Banner Ad Layer (D:\Logo\banners — < 20 MB RAM ring buffer)
// ============================================================================

std::vector<LogoFileInfo> OverlayCompositor::ListBanners(const std::string& directory_override) const {
    std::string dir = directory_override;
    if (dir.empty()) {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        dir = config_.banner.banner_directory;
    }
    if (dir.empty()) dir = "D:\\Logo\\banners";
    return ListLogos(dir);
}

bool OverlayCompositor::SetBannerConfig(const BannerOverlayConfig& cfg, bool restart_playback, std::string* error_out) {
    BannerOverlayConfig clean = cfg;
    if (clean.banner_directory.empty()) clean.banner_directory = "D:\\Logo\\banners";
    clean.opacity = std::clamp(clean.opacity, 0.0f, 1.0f);
    clean.fade_ms = std::clamp(clean.fade_ms, 0, 5000);

    bool prev_enabled = false;
    std::string prev_resolved;
    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        prev_enabled = config_.banner.enabled;
        prev_resolved = ResolveLogoPath(config_.banner.banner_directory, config_.banner.file_path);
        config_.banner = clean;
    }

    std::string resolved = ResolveLogoPath(clean.banner_directory, clean.file_path);

    if (clean.enabled && !resolved.empty()) {
        any_active_.store(true, std::memory_order_release);
        bool need_start = restart_playback || !prev_enabled || (resolved != prev_resolved);
        if (!need_start) {
            std::lock_guard<std::mutex> lock(banner_mutex_);
            if (banner_eof_ || (!banner_is_static_ && !banner_thread_.joinable())) need_start = true;
        }
        if (need_start) {
            StartBannerStream(resolved, clean.loop);
        }
    } else if (!clean.enabled) {
        StopBannerStream();
    }

    BC_LOG_INFO("Graphics", std::string("Banner ") + (clean.enabled ? "ON-AIR" : "OFF") +
                            " file=" + (clean.file_path.empty() ? "(none)" : clean.file_path) +
                            (clean.loop ? " [LOOP]" : " [ONCE]"));
    (void)error_out;
    return true;
}

void OverlayCompositor::StopBannerStream() {
    banner_gen_.fetch_add(1, std::memory_order_acq_rel);
    {
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_stop_flag_ = true;
    }
    banner_cv_.notify_all();
    if (banner_thread_.joinable()) {
        banner_thread_.join();
    }
    std::lock_guard<std::mutex> lock(banner_mutex_);
    banner_queue_.clear();
    banner_static_sprite_ = UyvaSprite{};
    banner_last_frame_ = UyvaSprite{};
    banner_has_last_frame_ = false;
    banner_is_static_ = false;
    banner_eof_ = false;
    banner_frame_index_ = 0;
    banner_total_frames_ = 0;
}

void OverlayCompositor::StartBannerStream(const std::string& resolved_path, bool loop) {
    StopBannerStream();
    uint64_t gen = banner_gen_.fetch_add(1, std::memory_order_acq_rel) + 1;
    {
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_stop_flag_ = false;
        banner_eof_ = false;
        banner_error_.clear();
        banner_active_path_ = resolved_path;
        banner_frame_index_ = 0;
        banner_total_frames_ = 0;
    }
    banner_thread_ = std::thread(&OverlayCompositor::BannerDecodeLoop, this, resolved_path, loop, gen);
}

void OverlayCompositor::BannerDecodeLoop(std::string resolved_path, bool loop, uint64_t gen) {
#ifdef _WIN32
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
#endif
    auto is_cancelled = [&]() {
        if (gen != banner_gen_.load(std::memory_order_acquire)) return true;
        std::lock_guard<std::mutex> lock(banner_mutex_);
        return banner_stop_flag_;
    };

    std::error_code ec;
#ifdef _WIN32
    if (!std::filesystem::exists(Utf8ToWide(resolved_path), ec)) {
#else
    if (!std::filesystem::exists(resolved_path, ec)) {
#endif
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_error_ = "Bant dosyası bulunamadı: " + resolved_path;
        banner_eof_ = true;
        BC_LOG_WARN("Graphics", banner_error_);
        return;
    }

    AVFormatContext* fmt_ctx = nullptr;
    if (avformat_open_input(&fmt_ctx, resolved_path.c_str(), nullptr, nullptr) < 0) {
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_error_ = "FFmpeg bant dosyasını açamadı";
        banner_eof_ = true;
        return;
    }

    auto cleanup = [&](AVCodecContext* dc, SwsContext* sws, AVPacket* p, AVFrame* f) {
        if (sws) sws_freeContext(sws);
        if (f) av_frame_free(&f);
        if (p) av_packet_free(&p);
        if (dc) avcodec_free_context(&dc);
        if (fmt_ctx) avformat_close_input(&fmt_ctx);
    };

    if (avformat_find_stream_info(fmt_ctx, nullptr) < 0) {
        cleanup(nullptr, nullptr, nullptr, nullptr);
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_error_ = "Bant akış bilgisi okunamadı";
        banner_eof_ = true;
        return;
    }

    int vstream = av_find_best_stream(fmt_ctx, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (vstream < 0) {
        cleanup(nullptr, nullptr, nullptr, nullptr);
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_error_ = "Bant dosyasında görüntü akışı yok";
        banner_eof_ = true;
        return;
    }

    AVStream* st = fmt_ctx->streams[vstream];
    const AVCodec* dec = avcodec_find_decoder(st->codecpar->codec_id);
    if (!dec) {
        cleanup(nullptr, nullptr, nullptr, nullptr);
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_error_ = "Desteklenmeyen bant codec'i";
        banner_eof_ = true;
        return;
    }

    AVCodecContext* dec_ctx = avcodec_alloc_context3(dec);
    if (!dec_ctx || avcodec_parameters_to_context(dec_ctx, st->codecpar) < 0 ||
        avcodec_open2(dec_ctx, dec, nullptr) < 0) {
        cleanup(dec_ctx, nullptr, nullptr, nullptr);
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_error_ = "Bant decoder başlatılamadı";
        banner_eof_ = true;
        return;
    }

    int est_frames = static_cast<int>(st->nb_frames);
    if (est_frames <= 0 && fmt_ctx->duration > 0) {
        est_frames = static_cast<int>((fmt_ctx->duration * 25LL) / AV_TIME_BASE);
    }
    {
        std::lock_guard<std::mutex> lock(banner_mutex_);
        banner_total_frames_ = std::max(0, est_frames);
    }

    int out_w = (dec_ctx->width > format_.width) ? format_.width : dec_ctx->width;
    int out_h = (dec_ctx->height > format_.height) ? format_.height : dec_ctx->height;

    SwsContext* sws = nullptr;
    AVPacket* pkt = av_packet_alloc();
    AVFrame* frame = av_frame_alloc();
    std::vector<uint8_t> rgba_buf(static_cast<size_t>(out_w) * static_cast<size_t>(out_h) * 4u);

    constexpr size_t kMaxBannerQueue = 16; // Bounded ~15 MB RAM regardless of 300 MB .mov file!
    int decoded_total = 0;

    auto push_frame = [&](AVFrame* f) -> bool {
        if (is_cancelled()) return false;
        AVPixelFormat src_fmt = static_cast<AVPixelFormat>(f->format);
        if (!sws) {
            sws = sws_getContext(f->width, f->height, src_fmt,
                                 out_w, out_h, AV_PIX_FMT_RGBA,
                                 SWS_BICUBIC, nullptr, nullptr, nullptr);
            if (!sws) return false;
        }
        uint8_t* dst_planes[4] = {rgba_buf.data(), nullptr, nullptr, nullptr};
        int dst_lines[4] = {out_w * 4, 0, 0, 0};
        sws_scale(sws, f->data, f->linesize, 0, f->height, dst_planes, dst_lines);

        UyvaSprite sp = BuildSpriteFromPixels(rgba_buf.data(), out_w, out_h, out_w * 4, false, false);
        decoded_total++;

        std::unique_lock<std::mutex> lock(banner_mutex_);
        banner_cv_.wait(lock, [&]() {
            return banner_stop_flag_ || gen != banner_gen_.load(std::memory_order_acquire) ||
                   banner_queue_.size() < kMaxBannerQueue;
        });
        if (banner_stop_flag_ || gen != banner_gen_.load(std::memory_order_acquire)) return false;
        banner_queue_.push_back(std::move(sp));
        return true;
    };

    // Check if static single-image extension (.png/.tga/.webp/.bmp)
    std::string ext = ToLowerAscii(std::filesystem::path(resolved_path).extension().string());
    bool static_ext = (ext == ".png" || ext == ".tga" || ext == ".webp" || ext == ".bmp" || ext == ".tif" || ext == ".tiff");

    while (!is_cancelled()) {
        int pass_frames = 0;
        while (!is_cancelled() && av_read_frame(fmt_ctx, pkt) >= 0) {
            if (pkt->stream_index == vstream) {
                if (avcodec_send_packet(dec_ctx, pkt) == 0) {
                    while (!is_cancelled() && avcodec_receive_frame(dec_ctx, frame) == 0) {
                        if (static_ext) {
                            AVPixelFormat src_fmt = static_cast<AVPixelFormat>(frame->format);
                            sws = sws_getContext(frame->width, frame->height, src_fmt,
                                                 out_w, out_h, AV_PIX_FMT_RGBA,
                                                 SWS_BICUBIC, nullptr, nullptr, nullptr);
                            if (sws) {
                                uint8_t* dp[4] = {rgba_buf.data(), nullptr, nullptr, nullptr};
                                int dl[4] = {out_w * 4, 0, 0, 0};
                                sws_scale(sws, frame->data, frame->linesize, 0, frame->height, dp, dl);
                                UyvaSprite sp = BuildSpriteFromPixels(rgba_buf.data(), out_w, out_h, out_w * 4, false, false);
                                std::lock_guard<std::mutex> lock(banner_mutex_);
                                banner_static_sprite_ = std::move(sp);
                                banner_is_static_ = true;
                                banner_total_frames_ = 1;
                            }
                            av_frame_unref(frame);
                            av_packet_unref(pkt);
                            cleanup(dec_ctx, sws, pkt, frame);
                            return;
                        }
                        if (!push_frame(frame)) {
                            av_frame_unref(frame);
                            av_packet_unref(pkt);
                            cleanup(dec_ctx, sws, pkt, frame);
                            return;
                        }
                        pass_frames++;
                        av_frame_unref(frame);
                    }
                }
            }
            av_packet_unref(pkt);
        }

        // Flush trailing frames
        avcodec_send_packet(dec_ctx, nullptr);
        while (!is_cancelled() && avcodec_receive_frame(dec_ctx, frame) == 0) {
            if (!push_frame(frame)) break;
            pass_frames++;
            av_frame_unref(frame);
        }

        // Read live loop preference in case operator toggled loop mid-flight
        bool should_loop = GetConfig().banner.loop;
        if (!should_loop || pass_frames == 0 || is_cancelled()) {
            std::lock_guard<std::mutex> lock(banner_mutex_);
            banner_eof_ = true;
            break;
        }

        // Seamless rewind to frame 0 for loop mode
        av_seek_frame(fmt_ctx, vstream, 0, AVSEEK_FLAG_BACKWARD);
        avcodec_flush_buffers(dec_ctx);
        {
            std::lock_guard<std::mutex> lock(banner_mutex_);
            banner_frame_index_ = 0;
        }
    }

    cleanup(dec_ctx, sws, pkt, frame);
}

// ============================================================================
// Subtitle / KJ / Scrolling Ticker Bar (GDI+ Cached Strip, < 0.2 ms/frame)
// ============================================================================

bool OverlayCompositor::SetSubtitleConfig(const SubtitleOverlayConfig& cfg, std::string* error_out) {
    SubtitleOverlayConfig clean = cfg;
    clean.bar_height = std::clamp(clean.bar_height, 24, 300);
    clean.y = std::clamp(clean.y, 0, std::max(0, format_.height - clean.bar_height));
    clean.font_size = std::clamp(clean.font_size, 14, 160);
    clean.scroll_speed = std::clamp(clean.scroll_speed, 20, 600);
    if (clean.font_family.empty()) clean.font_family = "Segoe UI";
    if (clean.bg_color.empty()) clean.bg_color = "#FFFFFF";
    if (clean.text_color.empty()) clean.text_color = "#0F172A";
    clean.bg_opacity = std::clamp(clean.bg_opacity, 0.0f, 1.0f);
    clean.opacity = std::clamp(clean.opacity, 0.0f, 1.0f);
    clean.fade_ms = std::clamp(clean.fade_ms, 0, 5000);

    bool text_changed = false;
    bool turned_on = false;
    bool turned_off = false;
    bool was_scroll = false;
    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        text_changed = (config_.subtitle.text != clean.text) ||
                       (config_.subtitle.scroll_enabled != clean.scroll_enabled);
        turned_on = (!config_.subtitle.enabled && clean.enabled);
        turned_off = (config_.subtitle.enabled && !clean.enabled);
        was_scroll = config_.subtitle.scroll_enabled;
        config_.subtitle = clean;
    }

    {
        std::lock_guard<std::mutex> lock(subtitle_mutex_);
        subtitle_cfg_revision_++;
        if (turned_on) {
            subtitle_draining_ = false;
            subtitle_drain_copies_ = 0;
            subtitle_scroll_x_ = static_cast<double>(format_.width);
        } else if (turned_off && was_scroll && clean.scroll_enabled && !clean.text.empty() && subtitle_text_width_ > 0) {
            if (subtitle_draining_) {
                // Second click while already draining -> stop immediately
                subtitle_draining_ = false;
                subtitle_drain_copies_ = 0;
            } else {
                // Graceful drain-out: let already visible copies finish scrolling off the left edge
                const int gap = std::max(56, clean.font_size * 2);
                const int stride_w = std::max(1, subtitle_text_width_ + gap);
                int visible_copies = 1;
                while (subtitle_scroll_x_ + static_cast<double>(visible_copies) * stride_w < static_cast<double>(format_.width)) {
                    visible_copies++;
                }
                subtitle_draining_ = true;
                subtitle_drain_copies_ = std::max(1, visible_copies);
            }
        } else if (!clean.enabled) {
            subtitle_draining_ = false;
            subtitle_drain_copies_ = 0;
        } else if (text_changed) {
            subtitle_scroll_x_ = static_cast<double>(format_.width);
        }
    }

    if ((clean.enabled || subtitle_draining_) && !clean.text.empty()) {
        any_active_.store(true, std::memory_order_release);
    }

    BC_LOG_INFO("Graphics", std::string("Subtitle ") +
                            (clean.enabled ? "ON-AIR" : (subtitle_draining_ ? "DRAINING" : "OFF")) +
                            (clean.scroll_enabled ? " [TICKER]" : " [STATIC]") +
                            " h=" + std::to_string(clean.bar_height) + "px y=" + std::to_string(clean.y) +
                            " font=" + clean.font_family + " " + std::to_string(clean.font_size) + "px");
    (void)error_out;
    return true;
}

void OverlayCompositor::UpdateSubtitleSpriteIfNeeded() {
    SubtitleOverlayConfig cfg;
    {
        std::lock_guard<std::mutex> lock(cfg_mutex_);
        cfg = config_.subtitle;
    }

    uint64_t rev = 0;
    {
        std::lock_guard<std::mutex> lock(subtitle_mutex_);
        rev = subtitle_cfg_revision_;
        if (rev == subtitle_rendered_revision_ && subtitle_text_strip_) {
            return;
        }
    }

    SubtitleStrip strip = RenderSubtitleTextStrip(cfg);
    int tw = strip.total_width;
    int th = strip.height;
    auto ptr = std::make_shared<SubtitleStrip>(std::move(strip));
    {
        std::lock_guard<std::mutex> lock(subtitle_mutex_);
        subtitle_text_strip_ = std::move(ptr);
        subtitle_text_width_ = tw;
        subtitle_text_height_ = th;
        subtitle_rendered_revision_ = rev;
    }
}

OverlayCompositor::SubtitleStrip OverlayCompositor::RenderSubtitleTextStrip(const SubtitleOverlayConfig& cfg) const {
    SubtitleStrip result;
#ifdef _WIN32
    if (!gdiplus_initialized_ || cfg.text.empty()) return result;

    // Normalize line breaks to single clean broadcast spacing (no artificial length cap!)
    std::string single_line;
    single_line.reserve(cfg.text.size() + 32);
    for (size_t i = 0; i < cfg.text.size(); ++i) {
        char c = cfg.text[i];
        if (c == '\r') continue;
        if (c == '\n') single_line += "   \xE2\x80\xA2   ";
        else single_line.push_back(c);
    }

    std::wstring wfont = Utf8ToWide(cfg.font_family);
    std::wstring wtext = Utf8ToWide(single_line);
    if (wtext.empty()) return result;

    Gdiplus::FontFamily family(wfont.c_str());
    const Gdiplus::FontFamily* use_family = family.IsAvailable()
                                                ? &family
                                                : Gdiplus::FontFamily::GenericSansSerif();
    int style = cfg.bold ? Gdiplus::FontStyleBold : Gdiplus::FontStyleRegular;
    Gdiplus::Font font(use_family, static_cast<Gdiplus::REAL>(cfg.font_size), style, Gdiplus::UnitPixel);

    Gdiplus::Bitmap scratch(16, 16, PixelFormat32bppPARGB);
    Gdiplus::Graphics mg(&scratch);
    mg.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);

    Gdiplus::StringFormat sf(Gdiplus::StringFormat::GenericTypographic());
    sf.SetFormatFlags(Gdiplus::StringFormatFlagsMeasureTrailingSpaces | Gdiplus::StringFormatFlagsNoWrap);

    uint8_t tr = 15, tg = 23, tb = 42;
    ParseHexColor(cfg.text_color, tr, tg, tb);
    Gdiplus::SolidBrush text_brush(Gdiplus::Color(255, tr, tg, tb));

    // Split unlimited-length text into <= 3600px GDI+ chunks so arbitrarily long tickers never truncate!
    constexpr int kMaxChunkPx = 3600;
    size_t pos = 0;
    int cursor_x = 0;
    int max_h = 0;

    while (pos < wtext.size()) {
        size_t take = std::min<size_t>(wtext.size() - pos, 180);
        // Shrink chunk if wider than kMaxChunkPx
        while (take > 1) {
            Gdiplus::RectF b{};
            mg.MeasureString(wtext.c_str() + pos, static_cast<INT>(take), &font, Gdiplus::PointF(0.0f, 0.0f), &sf, &b);
            if (b.Width + 16.0f <= static_cast<float>(kMaxChunkPx)) break;
            take = std::max<size_t>(1, take / 2);
        }
        // Prefer breaking at a space boundary if not at the end
        if (pos + take < wtext.size()) {
            size_t sp_idx = wtext.rfind(L' ', pos + take);
            if (sp_idx != std::wstring::npos && sp_idx > pos) {
                take = (sp_idx - pos) + 1;
            }
        }

        Gdiplus::RectF bounds{};
        mg.MeasureString(wtext.c_str() + pos, static_cast<INT>(take), &font, Gdiplus::PointF(0.0f, 0.0f), &sf, &bounds);

        int exact_w = std::max(2, static_cast<int>(std::ceil(bounds.Width)));
        int bmp_w = std::clamp(((exact_w + 16 + 1) & ~1), 32, 4096);
        int bmp_h = std::clamp(static_cast<int>(std::ceil(bounds.Height + 14.0f)), 24, 360);

        Gdiplus::Bitmap bmp(bmp_w, bmp_h, PixelFormat32bppPARGB);
        Gdiplus::Graphics g(&bmp);
        g.SetSmoothingMode(Gdiplus::SmoothingModeHighQuality);
        g.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);
        g.Clear(Gdiplus::Color(0, 0, 0, 0));
        g.DrawString(wtext.c_str() + pos, static_cast<INT>(take), &font, Gdiplus::PointF(0.0f, 5.0f), &sf, &text_brush);

        Gdiplus::Rect lock_rect(0, 0, bmp_w, bmp_h);
        Gdiplus::BitmapData bdata{};
        if (bmp.LockBits(&lock_rect, Gdiplus::ImageLockModeRead, PixelFormat32bppPARGB, &bdata) == Gdiplus::Ok) {
            UyvaSprite chunk = BuildSpriteFromPixels(reinterpret_cast<const uint8_t*>(bdata.Scan0),
                                                     bmp_w, bmp_h, bdata.Stride, true, true);
            bmp.UnlockBits(&bdata);
            chunk.x += cursor_x;
            result.chunks.push_back(std::move(chunk));
        }

        cursor_x += exact_w;
        max_h = std::max(max_h, bmp_h);
        pos += take;
    }

    result.total_width = cursor_x;
    result.height = max_h;
#endif
    return result;
}

void OverlayCompositor::CompositeSubtitleLayer(uint8_t* dst, int dst_w, int dst_h, size_t dst_stride,
                                               const SubtitleOverlayConfig& cfg, uint32_t opacity_256) {
    if (!dst || opacity_256 == 0) return;

    int y0 = std::clamp(cfg.y, 0, dst_h);
    int y1 = std::clamp(cfg.y + cfg.bar_height, 0, dst_h);
    if (y0 >= y1) return;

    // 1. Fast Rec.709 solid/semi-transparent full-width background bar
    if (cfg.bg_opacity > 0.01f) {
        uint8_t br = 255, bg = 255, bb = 255;
        ParseHexColor(cfg.bg_color, br, bg, bb);
        uint8_t by = RgbToY709(br, bg, bb);
        uint8_t bu = RgbToU709(br, bg, bb);
        uint8_t bv = RgbToV709(br, bg, bb);

        uint32_t bar_a = static_cast<uint32_t>(std::lround(cfg.bg_opacity * 255.0f));
        bar_a = (bar_a * opacity_256 + 128u) >> 8;
        if (bar_a > 255u) bar_a = 255u;

        // Subtle 2px darker top hairline accent for crisp TV broadcast separation
        uint8_t accent_y = (by > 40) ? static_cast<uint8_t>(by - 32) : static_cast<uint8_t>(std::min(235, by + 32));
        const int pairs = dst_w / 2;

        for (int y = y0; y < y1; ++y) {
            uint8_t* row = dst + static_cast<size_t>(y) * dst_stride;
            uint8_t ry = (y < y0 + 2) ? accent_y : by;
            if (bar_a == 255u) {
                for (int p = 0; p < pairs; ++p, row += 4) {
                    row[0] = bu; row[1] = ry; row[2] = bv; row[3] = ry;
                }
            } else {
                for (int p = 0; p < pairs; ++p, row += 4) {
                    row[0] = BlendByte(row[0], bu, bar_a);
                    row[1] = BlendByte(row[1], ry, bar_a);
                    row[2] = BlendByte(row[2], bv, bar_a);
                    row[3] = BlendByte(row[3], ry, bar_a);
                }
            }
        }
    }

    // 2. Render & composite crisp GDI+ text strip vertically centered inside the bar
    UpdateSubtitleSpriteIfNeeded();
    std::shared_ptr<SubtitleStrip> strip;
    int tw = 0, th = 0;
    {
        std::lock_guard<std::mutex> lock(subtitle_mutex_);
        strip = subtitle_text_strip_;
        tw = subtitle_text_width_;
        th = subtitle_text_height_;
    }
    if (!strip || strip->chunks.empty() || tw <= 0 || th <= 0) return;

    int text_y = y0 + (cfg.bar_height - th) / 2;
    if (cfg.scroll_enabled) {
        const double fps = static_cast<double>(format_.fps_num) / static_cast<double>(std::max(1, format_.fps_den));
        const int gap = std::max(56, cfg.font_size * 2); // Clean light breathing room so copies chain seamlessly
        const int stride_w = std::max(1, tw + gap);

        double cur_x = 0.0;
        int max_k = 0;
        {
            std::lock_guard<std::mutex> lock(subtitle_mutex_);
            if (cfg.enabled) {
                subtitle_scroll_x_ -= static_cast<double>(cfg.scroll_speed) / fps;
                while (subtitle_scroll_x_ <= -static_cast<double>(stride_w)) {
                    subtitle_scroll_x_ += static_cast<double>(stride_w);
                }
                max_k = 64;
            } else if (subtitle_draining_) {
                subtitle_scroll_x_ -= static_cast<double>(cfg.scroll_speed) / fps;
                double last_tail = subtitle_scroll_x_ + static_cast<double>(std::max(0, subtitle_drain_copies_ - 1)) * stride_w + tw;
                if (last_tail <= 0.0) {
                    subtitle_draining_ = false;
                    subtitle_drain_copies_ = 0;
                    max_k = 0; // Drain complete: draw ZERO text so bar fades out cleanly without 1-frame flash
                } else {
                    max_k = std::max(0, subtitle_drain_copies_);
                }
            } else {
                // Disabled and drain already completed: bar is fading out; never wrap or draw text
                max_k = 0;
            }
            cur_x = subtitle_scroll_x_;
        }

        // Draw continuous chain copies across the screen (or only remaining copies during graceful drain-out)
        for (int k = 0; k < max_k; ++k) {
            int copy_x = static_cast<int>(std::lround(cur_x)) + k * stride_w;
            if (copy_x >= dst_w) break;
            if (copy_x + tw <= 0) continue;
            for (const auto& chunk : strip->chunks) {
                int cx = copy_x + chunk.x;
                if (cx >= dst_w || cx + chunk.w <= 0) continue;
                BlendSpriteOntoUyvy(dst, dst_w, dst_h, dst_stride, chunk, copy_x, text_y, opacity_256);
            }
        }
    } else {
        int base_x = (dst_w - tw) / 2;
        for (const auto& chunk : strip->chunks) {
            BlendSpriteOntoUyvy(dst, dst_w, dst_h, dst_stride, chunk, base_x, text_y, opacity_256);
        }
    }
}

} // namespace broadcast
