// Isolated CEF 131 Off-Screen HTML Renderer (BroadcastHtmlRenderer.exe)
// Renders transparent 1920x1080 HTML5/CSS3/JS overlays (e.g. Imsakiye) at 25fps
// into lock-free double-buffered Shared Memory for BroadcastEngineService.exe.
// Uses pure CEF C API loaded dynamically from libcef.dll (100% compiler-ABI agnostic).

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include "broadcast/graphics/html_overlay_shm.hpp"

#include "include/capi/cef_app_capi.h"
#include "include/capi/cef_browser_capi.h"
#include "include/capi/cef_browser_process_handler_capi.h"
#include "include/capi/cef_client_capi.h"
#include "include/capi/cef_command_line_capi.h"
#include "include/capi/cef_frame_capi.h"
#include "include/capi/cef_life_span_handler_capi.h"
#include "include/capi/cef_load_handler_capi.h"
#include "include/capi/cef_render_handler_capi.h"
#include "include/capi/cef_task_capi.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace {

using namespace broadcast;

// Dynamic function pointers resolved from libcef.dll
struct CefApi {
    HMODULE dll = nullptr;
    decltype(&cef_execute_process) execute_process = nullptr;
    decltype(&cef_initialize) initialize = nullptr;
    decltype(&cef_shutdown) shutdown = nullptr;
    decltype(&cef_run_message_loop) run_message_loop = nullptr;
    decltype(&cef_quit_message_loop) quit_message_loop = nullptr;
    decltype(&cef_browser_host_create_browser) create_browser = nullptr;
    decltype(&cef_post_task) post_task = nullptr;
    decltype(&cef_string_utf8_to_utf16) utf8_to_utf16 = nullptr;
    decltype(&cef_string_utf16_clear) utf16_clear = nullptr;

    bool Load(const std::wstring& exe_dir) {
        std::wstring cef_dll = exe_dir + L"\\libcef.dll";
        SetDllDirectoryW(exe_dir.c_str());
        dll = LoadLibraryExW(cef_dll.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (!dll) {
            dll = LoadLibraryW(L"libcef.dll");
        }
        if (!dll) return false;

        auto load_fn = [&](const char* name, auto& out) -> bool {
            out = reinterpret_cast<std::remove_reference_t<decltype(out)>>(GetProcAddress(dll, name));
            return out != nullptr;
        };

        return load_fn("cef_execute_process", execute_process) &&
               load_fn("cef_initialize", initialize) &&
               load_fn("cef_shutdown", shutdown) &&
               load_fn("cef_run_message_loop", run_message_loop) &&
               load_fn("cef_quit_message_loop", quit_message_loop) &&
               load_fn("cef_browser_host_create_browser", create_browser) &&
               load_fn("cef_post_task", post_task) &&
               load_fn("cef_string_utf8_to_utf16", utf8_to_utf16) &&
               load_fn("cef_string_utf16_clear", utf16_clear);
    }
};

CefApi g_cef;
HtmlOverlayShmBlock* g_shm = nullptr;
HANDLE g_shm_handle = nullptr;
std::atomic<bool> g_watcher_stop{false};
std::mutex g_browser_mutex;
cef_browser_t* g_browser = nullptr;
int g_view_w = 1920;
int g_view_h = 1080;
int g_view_fps = 25;

uint64_t EpochMsNow() {
    using namespace std::chrono;
    return static_cast<uint64_t>(duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count());
}

std::wstring GetExeDir() {
    wchar_t buf[MAX_PATH * 2]{};
    DWORD n = GetModuleFileNameW(nullptr, buf, static_cast<DWORD>(std::size(buf)));
    if (n == 0) return L".";
    return std::filesystem::path(buf).parent_path().wstring();
}

std::string WideToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (len <= 0) return {};
    std::string s(static_cast<size_t>(len - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), -1, s.data(), len, nullptr, nullptr);
    return s;
}

void SetCefStringUtf8(const std::string& utf8, cef_string_t* out) {
    std::memset(out, 0, sizeof(cef_string_t));
    if (!utf8.empty()) {
        g_cef.utf8_to_utf16(utf8.c_str(), utf8.size(), out);
    }
}

void SetShmStatus(const std::string& text) {
    if (!g_shm) return;
    std::memset(g_shm->status_text, 0, sizeof(g_shm->status_text));
    std::strncpy(g_shm->status_text, text.c_str(), sizeof(g_shm->status_text) - 1);
}

// Static immortal ref-counted CEF base helper for singleton handler structs
struct StaticRefBase {
    static void CEF_CALLBACK AddRef(cef_base_ref_counted_t*) {}
    static int CEF_CALLBACK Release(cef_base_ref_counted_t*) { return 0; }
    static int CEF_CALLBACK HasOneRef(cef_base_ref_counted_t*) { return 1; }
    static int CEF_CALLBACK HasAtLeastOneRef(cef_base_ref_counted_t*) { return 1; }

    static void Init(cef_base_ref_counted_t& b, size_t sz) {
        b.size = sz;
        b.add_ref = &AddRef;
        b.release = &Release;
        b.has_one_ref = &HasOneRef;
        b.has_at_least_one_ref = &HasAtLeastOneRef;
    }
};

// Heap-allocated CEF UI-thread closure task
struct ClosureTask {
    cef_task_t task{};
    std::atomic<int> refs{1};
    std::function<void()> fn;

    static void CEF_CALLBACK AddRef(cef_base_ref_counted_t* self) {
        reinterpret_cast<ClosureTask*>(self)->refs.fetch_add(1, std::memory_order_relaxed);
    }
    static int CEF_CALLBACK Release(cef_base_ref_counted_t* self) {
        auto* t = reinterpret_cast<ClosureTask*>(self);
        if (t->refs.fetch_sub(1, std::memory_order_acq_rel) == 1) {
            delete t;
            return 1;
        }
        return 0;
    }
    static int CEF_CALLBACK HasOneRef(cef_base_ref_counted_t* self) {
        return reinterpret_cast<ClosureTask*>(self)->refs.load(std::memory_order_relaxed) == 1 ? 1 : 0;
    }
    static int CEF_CALLBACK HasAtLeastOneRef(cef_base_ref_counted_t* self) {
        return reinterpret_cast<ClosureTask*>(self)->refs.load(std::memory_order_relaxed) >= 1 ? 1 : 0;
    }
    static void CEF_CALLBACK Execute(cef_task_t* self) {
        auto* t = reinterpret_cast<ClosureTask*>(self);
        if (t->fn) t->fn();
    }

    static void PostToUi(std::function<void()> fn) {
        auto* t = new ClosureTask();
        t->task.base.size = sizeof(cef_task_t);
        t->task.base.add_ref = &AddRef;
        t->task.base.release = &Release;
        t->task.base.has_one_ref = &HasOneRef;
        t->task.base.has_at_least_one_ref = &HasAtLeastOneRef;
        t->task.execute = &Execute;
        t->fn = std::move(fn);
        if (!g_cef.post_task(TID_UI, &t->task)) {
            Release(&t->task.base);
        }
    }
};

// ============================================================================
// CEF Handlers (Render, LifeSpan, Load, Client, BrowserProcess, App)
// ============================================================================

cef_render_handler_t g_render_handler{};
cef_life_span_handler_t g_life_span_handler{};
cef_load_handler_t g_load_handler{};
cef_client_t g_client{};
cef_browser_process_handler_t g_browser_process_handler{};
cef_app_t g_app{};

void CEF_CALLBACK OnGetViewRect(cef_render_handler_t*, cef_browser_t*, cef_rect_t* rect) {
    rect->x = 0;
    rect->y = 0;
    rect->width = g_view_w;
    rect->height = g_view_h;
}

int CEF_CALLBACK OnGetScreenInfo(cef_render_handler_t*, cef_browser_t*, cef_screen_info_t* info) {
    info->device_scale_factor = 1.0f;
    info->depth = 32;
    info->depth_per_component = 8;
    info->is_monochrome = 0;
    info->rect = {0, 0, g_view_w, g_view_h};
    info->available_rect = {0, 0, g_view_w, g_view_h};
    return 1;
}

void CEF_CALLBACK OnPaint(cef_render_handler_t*, cef_browser_t*, cef_paint_element_type_t type,
                          size_t, cef_rect_t const*, const void* buffer, int width, int height) {
    if (type != PET_VIEW || !buffer || !g_shm || width <= 0 || height <= 0) return;

    const int copy_w = std::min(width, kHtmlOverlayMaxWidth);
    const int copy_h = std::min(height, kHtmlOverlayMaxHeight);

    const uint32_t cur = g_shm->active_slot.load(std::memory_order_acquire) & 1u;
    const uint32_t next = cur ^ 1u;
    uint8_t* dst = g_shm->slots[next];
    const uint8_t* src = static_cast<const uint8_t*>(buffer);

    const size_t src_stride = static_cast<size_t>(width) * 4u;
    const size_t dst_stride = static_cast<size_t>(kHtmlOverlayMaxWidth) * 4u;
    const size_t copy_bytes = static_cast<size_t>(copy_w) * 4u;

    int min_x = copy_w, min_y = copy_h, max_x = -1, max_y = -1;

    for (int y = 0; y < copy_h; ++y) {
        const uint8_t* srow = src + static_cast<size_t>(y) * src_stride;
        uint8_t* drow = dst + static_cast<size_t>(y) * dst_stride;
        std::memcpy(drow, srow, copy_bytes);

        // Fast 64-bit scan to find non-transparent pixels on this row
        int row_first = -1;
        int row_last = -1;
        const int pairs = copy_w / 2;
        for (int p = 0; p < pairs; ++p) {
            uint64_t two_px = 0;
            std::memcpy(&two_px, srow + static_cast<size_t>(p) * 8u, 8);
            if ((two_px & 0xFF000000FF000000ULL) != 0ULL) {
                int px = p * 2;
                if (row_first < 0) row_first = px;
                row_last = px + 1;
            }
        }
        if (row_first >= 0) {
            if (row_first < min_x) min_x = row_first;
            if (row_last > max_x) max_x = row_last;
            if (y < min_y) min_y = y;
            if (y > max_y) max_y = y;
        }
    }

    uint64_t seq = g_shm->frame_seq.fetch_add(1, std::memory_order_relaxed) + 1;
    auto& meta = g_shm->slot_meta[next];
    if (max_x >= min_x && max_y >= min_y) {
        meta.bbox_x = min_x & ~1;
        meta.bbox_y = min_y;
        meta.bbox_w = std::min(copy_w - meta.bbox_x, ((max_x - meta.bbox_x + 2) & ~1));
        meta.bbox_h = max_y - min_y + 1;
    } else {
        meta.bbox_x = 0;
        meta.bbox_y = 0;
        meta.bbox_w = 0;
        meta.bbox_h = 0;
    }
    meta.frame_seq = seq;

    g_shm->active_slot.store(next, std::memory_order_release);
    g_shm->heartbeat_ms.store(EpochMsNow(), std::memory_order_release);
    if (g_shm->renderer_ready.load(std::memory_order_relaxed) == 0u) {
        g_shm->renderer_ready.store(1u, std::memory_order_release);
        SetShmStatus("Aktif (25fps OSR)");
    }
}

void CEF_CALLBACK OnAfterCreated(cef_life_span_handler_t*, cef_browser_t* browser) {
    if (!browser) return;
    browser->base.add_ref(&browser->base);
    std::lock_guard<std::mutex> lock(g_browser_mutex);
    g_browser = browser;
}

int CEF_CALLBACK OnDoClose(cef_life_span_handler_t*, cef_browser_t*) {
    return 0; // Allow immediate close for windowless browser
}

void CEF_CALLBACK OnBeforeClose(cef_life_span_handler_t*, cef_browser_t* browser) {
    {
        std::lock_guard<std::mutex> lock(g_browser_mutex);
        if (g_browser) {
            g_browser->base.release(&g_browser->base);
            g_browser = nullptr;
        }
    }
    (void)browser;
    g_cef.quit_message_loop();
}

void CEF_CALLBACK OnLoadEnd(cef_load_handler_t*, cef_browser_t*, cef_frame_t* frame, int http_status) {
    if (!frame || !frame->is_main(frame)) return;
    if (g_shm) {
        g_shm->renderer_ready.store(1u, std::memory_order_release);
        SetShmStatus("Yüklendi (HTTP " + std::to_string(http_status) + ")");
    }
}

void CEF_CALLBACK OnLoadError(cef_load_handler_t*, cef_browser_t*, cef_frame_t* frame,
                              cef_errorcode_t err_code, const cef_string_t*, const cef_string_t*) {
    if (!frame || !frame->is_main(frame)) return;
    if (err_code == ERR_ABORTED) return;
    if (g_shm) {
        g_shm->renderer_ready.store(2u, std::memory_order_release);
        SetShmStatus("Sayfa yükleme hatası (kod=" + std::to_string(static_cast<int>(err_code)) + ")");
    }
}

cef_render_handler_t* CEF_CALLBACK GetRenderHandler(cef_client_t*) {
    g_render_handler.base.add_ref(&g_render_handler.base);
    return &g_render_handler;
}

cef_life_span_handler_t* CEF_CALLBACK GetLifeSpanHandler(cef_client_t*) {
    g_life_span_handler.base.add_ref(&g_life_span_handler.base);
    return &g_life_span_handler;
}

cef_load_handler_t* CEF_CALLBACK GetLoadHandler(cef_client_t*) {
    g_load_handler.base.add_ref(&g_load_handler.base);
    return &g_load_handler;
}

void CEF_CALLBACK OnContextInitialized(cef_browser_process_handler_t*) {
    cef_window_info_t win_info{};
    win_info.windowless_rendering_enabled = 1;
    win_info.shared_texture_enabled = 0;
    win_info.external_begin_frame_enabled = 0;
    win_info.runtime_style = CEF_RUNTIME_STYLE_ALLOY;

    cef_browser_settings_t bsettings{};
    bsettings.size = sizeof(cef_browser_settings_t);
    bsettings.windowless_frame_rate = g_view_fps;
    bsettings.background_color = 0x00000000; // Transparent alpha!

    std::string initial_url = (g_shm && g_shm->url[0] != '\0') ? std::string(g_shm->url) : "about:blank";
    cef_string_t cef_url{};
    SetCefStringUtf8(initial_url, &cef_url);

    g_client.base.add_ref(&g_client.base);
    g_cef.create_browser(&win_info, &g_client, &cef_url, &bsettings, nullptr, nullptr);
    g_cef.utf16_clear(&cef_url);
}

void CEF_CALLBACK OnBeforeCommandLineProcessing(cef_app_t*, const cef_string_t*,
                                                cef_command_line_t* cmd) {
    if (!cmd) return;
    auto add_sw = [&](const char* sw) {
        cef_string_t s{};
        SetCefStringUtf8(sw, &s);
        cmd->append_switch(cmd, &s);
        g_cef.utf16_clear(&s);
    };
    auto add_kv = [&](const char* k, const char* v) {
        cef_string_t sk{}, sv{};
        SetCefStringUtf8(k, &sk);
        SetCefStringUtf8(v, &sv);
        cmd->append_switch_with_value(cmd, &sk, &sv);
        g_cef.utf16_clear(&sk);
        g_cef.utf16_clear(&sv);
    };

    // Windows Server 2016 + Session 0 Service safe offscreen flags
    add_sw("disable-gpu");
    add_sw("disable-gpu-compositing");
    add_sw("disable-gpu-sandbox");
    add_sw("no-sandbox");
    add_sw("allow-file-access-from-files");
    add_sw("allow-universal-access-from-files");
    add_sw("disable-background-timer-throttling");
    add_sw("disable-renderer-backgrounding");
    add_sw("disable-backgrounding-occluded-windows");
    add_sw("mute-audio");
    add_kv("autoplay-policy", "no-user-gesture-required");
}

cef_browser_process_handler_t* CEF_CALLBACK GetBrowserProcessHandler(cef_app_t*) {
    g_browser_process_handler.base.add_ref(&g_browser_process_handler.base);
    return &g_browser_process_handler;
}

void InitHandlers() {
    StaticRefBase::Init(g_render_handler.base, sizeof(cef_render_handler_t));
    g_render_handler.get_view_rect = &OnGetViewRect;
    g_render_handler.get_screen_info = &OnGetScreenInfo;
    g_render_handler.on_paint = &OnPaint;

    StaticRefBase::Init(g_life_span_handler.base, sizeof(cef_life_span_handler_t));
    g_life_span_handler.on_after_created = &OnAfterCreated;
    g_life_span_handler.do_close = &OnDoClose;
    g_life_span_handler.on_before_close = &OnBeforeClose;

    StaticRefBase::Init(g_load_handler.base, sizeof(cef_load_handler_t));
    g_load_handler.on_load_end = &OnLoadEnd;
    g_load_handler.on_load_error = &OnLoadError;

    StaticRefBase::Init(g_client.base, sizeof(cef_client_t));
    g_client.get_render_handler = &GetRenderHandler;
    g_client.get_life_span_handler = &GetLifeSpanHandler;
    g_client.get_load_handler = &GetLoadHandler;

    StaticRefBase::Init(g_browser_process_handler.base, sizeof(cef_browser_process_handler_t));
    g_browser_process_handler.on_context_initialized = &OnContextInitialized;

    StaticRefBase::Init(g_app.base, sizeof(cef_app_t));
    g_app.on_before_command_line_processing = &OnBeforeCommandLineProcessing;
    g_app.get_browser_process_handler = &GetBrowserProcessHandler;
}

bool IsParentAlive(uint32_t pid) {
    if (pid == 0) return true;
    HANDLE h = OpenProcess(SYNCHRONIZE, FALSE, pid);
    if (!h) {
        // Access denied means process exists under higher privilege (e.g. SYSTEM)
        return GetLastError() == ERROR_ACCESS_DENIED;
    }
    DWORD wait = WaitForSingleObject(h, 0);
    CloseHandle(h);
    return wait == WAIT_TIMEOUT;
}

void WatcherLoop() {
    uint32_t last_url_seq = g_shm ? g_shm->url_seq.load(std::memory_order_acquire) : 0;
    uint32_t last_reload_seq = g_shm ? g_shm->reload_seq.load(std::memory_order_acquire) : 0;
    uint32_t parent_pid = g_shm ? g_shm->parent_pid : 0;
    int parent_check_tick = 0;

    while (!g_watcher_stop.load(std::memory_order_acquire)) {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        if (!g_shm) continue;

        g_shm->heartbeat_ms.store(EpochMsNow(), std::memory_order_release);

        bool should_exit = (g_shm->shutdown_flag.load(std::memory_order_acquire) != 0);
        if (!should_exit && (++parent_check_tick >= 10)) {
            parent_check_tick = 0;
            if (!IsParentAlive(parent_pid)) {
                should_exit = true;
            }
        }

        if (should_exit) {
            ClosureTask::PostToUi([]() {
                cef_browser_t* b = nullptr;
                {
                    std::lock_guard<std::mutex> lock(g_browser_mutex);
                    b = g_browser;
                    if (b) b->base.add_ref(&b->base);
                }
                if (b) {
                    cef_browser_host_t* host = b->get_host(b);
                    if (host) {
                        host->close_browser(host, 1);
                        host->base.release(&host->base);
                    }
                    b->base.release(&b->base);
                } else {
                    g_cef.quit_message_loop();
                }
            });
            break;
        }

        uint32_t cur_url_seq = g_shm->url_seq.load(std::memory_order_acquire);
        if (cur_url_seq != last_url_seq) {
            last_url_seq = cur_url_seq;
            std::string new_url(g_shm->url);
            ClosureTask::PostToUi([new_url]() {
                cef_browser_t* b = nullptr;
                {
                    std::lock_guard<std::mutex> lock(g_browser_mutex);
                    b = g_browser;
                    if (b) b->base.add_ref(&b->base);
                }
                if (b) {
                    cef_frame_t* mf = b->get_main_frame(b);
                    if (mf) {
                        cef_string_t cu{};
                        SetCefStringUtf8(new_url, &cu);
                        mf->load_url(mf, &cu);
                        g_cef.utf16_clear(&cu);
                        mf->base.release(&mf->base);
                    }
                    b->base.release(&b->base);
                }
            });
        }

        uint32_t cur_reload_seq = g_shm->reload_seq.load(std::memory_order_acquire);
        if (cur_reload_seq != last_reload_seq) {
            last_reload_seq = cur_reload_seq;
            ClosureTask::PostToUi([]() {
                cef_browser_t* b = nullptr;
                {
                    std::lock_guard<std::mutex> lock(g_browser_mutex);
                    b = g_browser;
                    if (b) b->base.add_ref(&b->base);
                }
                if (b) {
                    b->reload_ignore_cache(b);
                    b->base.release(&b->base);
                }
            });
        }
    }
}

std::string ParseShmArg(int argc, char** argv) {
    for (int i = 1; i < argc; ++i) {
        std::string a(argv[i]);
        if (a.rfind("--shm=", 0) == 0) {
            return a.substr(6);
        }
    }
    return "Global\\BroadcastEngine_HtmlOverlay_v1";
}

} // namespace

int main(int argc, char** argv) {
    std::wstring exe_dir = GetExeDir();
    if (!g_cef.Load(exe_dir)) {
        return 10;
    }

    InitHandlers();

    cef_main_args_t main_args{};
    main_args.instance = GetModuleHandleW(nullptr);

    // Handle CEF child subprocesses (--type=renderer, --type=utility, etc.) immediately
    g_app.base.add_ref(&g_app.base);
    int sub_exit = g_cef.execute_process(&main_args, &g_app, nullptr);
    if (sub_exit >= 0) {
        return sub_exit;
    }

    // Main Browser Process: attach to Shared Memory created by BroadcastEngineService
    std::string shm_name = ParseShmArg(argc, argv);
    g_shm_handle = OpenFileMappingA(FILE_MAP_ALL_ACCESS, FALSE, shm_name.c_str());
    if (!g_shm_handle) {
        return 11;
    }
    g_shm = reinterpret_cast<HtmlOverlayShmBlock*>(
        MapViewOfFile(g_shm_handle, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(HtmlOverlayShmBlock)));
    if (!g_shm || g_shm->magic != kHtmlOverlayShmMagic) {
        if (g_shm) UnmapViewOfFile(g_shm);
        CloseHandle(g_shm_handle);
        return 12;
    }

    g_view_w = std::clamp(static_cast<int>(g_shm->width), 320, kHtmlOverlayMaxWidth);
    g_view_h = std::clamp(static_cast<int>(g_shm->height), 240, kHtmlOverlayMaxHeight);
    g_view_fps = std::clamp(static_cast<int>(g_shm->fps), 1, 60);
    g_shm->heartbeat_ms.store(EpochMsNow(), std::memory_order_release);
    SetShmStatus("CEF Başlatılıyor...");

    // Prepare isolated cache folder in %TEMP% (works cleanly in Session 0 SYSTEM too)
    wchar_t temp_dir[MAX_PATH]{};
    GetTempPathW(MAX_PATH, temp_dir);
    std::filesystem::path cache_dir = std::filesystem::path(temp_dir) / L"BroadcastHtmlRenderer_Cache";
    std::error_code ec;
    std::filesystem::create_directories(cache_dir, ec);

    cef_settings_t settings{};
    settings.size = sizeof(cef_settings_t);
    settings.no_sandbox = 1;
    settings.windowless_rendering_enabled = 1;
    settings.multi_threaded_message_loop = 0;
    settings.log_severity = LOGSEVERITY_WARNING;
    settings.background_color = 0x00000000;

    std::string exe_dir_utf8 = WideToUtf8(exe_dir);
    std::string locales_utf8 = WideToUtf8((std::filesystem::path(exe_dir) / L"locales").wstring());
    std::string cache_utf8 = WideToUtf8(cache_dir.wstring());
    std::string log_utf8 = WideToUtf8((cache_dir / L"cef_debug.log").wstring());

    SetCefStringUtf8(exe_dir_utf8, &settings.resources_dir_path);
    SetCefStringUtf8(locales_utf8, &settings.locales_dir_path);
    SetCefStringUtf8(cache_utf8, &settings.root_cache_path);
    SetCefStringUtf8(log_utf8, &settings.log_file);

    g_app.base.add_ref(&g_app.base);
    int init_ok = g_cef.initialize(&main_args, &settings, &g_app, nullptr);

    g_cef.utf16_clear(&settings.resources_dir_path);
    g_cef.utf16_clear(&settings.locales_dir_path);
    g_cef.utf16_clear(&settings.root_cache_path);
    g_cef.utf16_clear(&settings.log_file);

    if (!init_ok) {
        g_shm->renderer_ready.store(2u, std::memory_order_release);
        SetShmStatus("cef_initialize başarısız");
        UnmapViewOfFile(g_shm);
        CloseHandle(g_shm_handle);
        return 13;
    }

    std::thread watcher(&WatcherLoop);
    g_cef.run_message_loop();

    g_watcher_stop.store(true, std::memory_order_release);
    if (watcher.joinable()) watcher.join();

    g_cef.shutdown();

    if (g_shm) {
        g_shm->renderer_ready.store(0u, std::memory_order_release);
        UnmapViewOfFile(g_shm);
        g_shm = nullptr;
    }
    if (g_shm_handle) {
        CloseHandle(g_shm_handle);
        g_shm_handle = nullptr;
    }
    return 0;
}
