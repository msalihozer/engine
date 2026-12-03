#pragma once

#include <atomic>
#include <cstdint>

namespace broadcast {

constexpr uint32_t kHtmlOverlayShmMagic = 0x4243484Du; // 'BCHM'
constexpr uint32_t kHtmlOverlayShmVersion = 1u;
constexpr int kHtmlOverlayMaxWidth = 1920;
constexpr int kHtmlOverlayMaxHeight = 1080;
constexpr size_t kHtmlOverlayFrameBytes =
    static_cast<size_t>(kHtmlOverlayMaxWidth) * static_cast<size_t>(kHtmlOverlayMaxHeight) * 4u;

struct alignas(64) HtmlOverlaySlotMeta {
    int32_t bbox_x = 0;
    int32_t bbox_y = 0;
    int32_t bbox_w = 0;
    int32_t bbox_h = 0;
    uint64_t frame_seq = 0;
};

// Lock-free double-buffered Shared Memory layout between BroadcastEngineService
// and the isolated CEF offscreen helper process (BroadcastHtmlRenderer.exe).
struct alignas(64) HtmlOverlayShmBlock {
    uint32_t magic = kHtmlOverlayShmMagic;
    uint32_t version = kHtmlOverlayShmVersion;
    uint32_t width = kHtmlOverlayMaxWidth;
    uint32_t height = kHtmlOverlayMaxHeight;
    uint32_t fps = 25;
    uint32_t parent_pid = 0;

    std::atomic<uint32_t> active_slot{0};    // 0 or 1 (written by CEF renderer)
    std::atomic<uint64_t> frame_seq{0};      // Monotonic rendered frame counter
    std::atomic<uint64_t> heartbeat_ms{0};   // Renderer epoch ms heartbeat
    std::atomic<uint32_t> renderer_ready{0}; // 0=starting, 1=loaded/active, 2=error

    // Engine -> Renderer commands
    std::atomic<uint32_t> url_seq{0};        // Incremented whenever url[] changes
    std::atomic<uint32_t> reload_seq{0};     // Incremented to force reload ignoring cache
    std::atomic<uint32_t> shutdown_flag{0};  // Set to 1 for graceful helper exit

    HtmlOverlaySlotMeta slot_meta[2];

    char url[1024]{};
    char status_text[256]{};

    // Double-buffered premultiplied BGRA frames (1920x1080x4 each)
    alignas(64) uint8_t slots[2][kHtmlOverlayFrameBytes];
};

} // namespace broadcast
