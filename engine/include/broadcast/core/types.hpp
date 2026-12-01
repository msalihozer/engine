#pragma once

#include <array>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <new>
#include <string>
#include <vector>
#ifdef _WIN32
#include <malloc.h>
#endif

namespace broadcast {

// 4096-byte page-aligned allocator for optimal AJA/DeckLink PCIe scatter-gather DMA
template <typename T, size_t Alignment = 4096>
struct PageAlignedAllocator {
    using value_type = T;
    template <typename U>
    struct rebind {
        using other = PageAlignedAllocator<U, Alignment>;
    };
    PageAlignedAllocator() noexcept = default;
    template <typename U>
    PageAlignedAllocator(const PageAlignedAllocator<U, Alignment>&) noexcept {}

    T* allocate(size_t n) {
        if (n == 0) return nullptr;
        size_t bytes = n * sizeof(T);
#ifdef _WIN32
        void* p = _aligned_malloc(bytes, Alignment);
        if (!p) throw std::bad_alloc();
        return static_cast<T*>(p);
#else
        void* p = nullptr;
        if (posix_memalign(&p, Alignment, bytes) != 0 || !p) throw std::bad_alloc();
        return static_cast<T*>(p);
#endif
    }

    void deallocate(T* p, size_t) noexcept {
        if (!p) return;
#ifdef _WIN32
        _aligned_free(p);
#else
        std::free(p);
#endif
    }

    template <typename U>
    bool operator==(const PageAlignedAllocator<U, Alignment>&) const noexcept { return true; }
    template <typename U>
    bool operator!=(const PageAlignedAllocator<U, Alignment>&) const noexcept { return false; }
};

constexpr int kMaxAudioChannels = 16;

enum class VideoStandard {
    HD_1080i50,
    HD_1080p50,
    HD_1080p25,
    UHD_2160p50
};

enum class PixelFormat {
    UYVY_8BIT, // 4:2:2 packed 8-bit (2 bytes/pixel, canonical internal & SDI format)
    V210_10BIT // 4:2:2 packed 10-bit (16 bytes per 6 pixels, broadcast 10-bit SDI)
};

enum class FrameSource : uint8_t {
    Black = 0,
    FileClip = 1,
    LiveSdi = 2,
    FailsafeBars = 3,
    FailsafeSlate = 4
};

struct VideoFormatSpec {
    VideoStandard standard = VideoStandard::HD_1080i50;
    int width = 1920;
    int height = 1080;
    int fps_num = 25;
    int fps_den = 1;
    bool interlaced = true;
    bool top_field_first = true;
    int audio_sample_rate = 48000;
    int audio_channels = 8;
    int samples_per_frame = 1920; // 48000 / 25 = exact 1920 samples/frame
    PixelFormat pixel_format = PixelFormat::UYVY_8BIT;

    size_t video_line_stride() const {
        if (pixel_format == PixelFormat::V210_10BIT) {
            return static_cast<size_t>(((width + 47) / 48) * 128);
        }
        return static_cast<size_t>(width) * 2; // UYVY
    }

    size_t video_buffer_size() const {
        return video_line_stride() * static_cast<size_t>(height);
    }

    size_t audio_buffer_samples() const {
        return static_cast<size_t>(samples_per_frame) * static_cast<size_t>(audio_channels);
    }

    double frame_duration_ms() const {
        return 1000.0 * static_cast<double>(fps_den) / static_cast<double>(fps_num);
    }

    int64_t frame_duration_ns() const {
        return (1000000000LL * static_cast<int64_t>(fps_den)) / static_cast<int64_t>(fps_num);
    }

    static VideoFormatSpec FromString(const std::string& name, int audio_ch = 8) {
        VideoFormatSpec spec;
        spec.audio_channels = (audio_ch == 16) ? 16 : 8;
        if (name == "1080p50") {
            spec.standard = VideoStandard::HD_1080p50;
            spec.width = 1920;
            spec.height = 1080;
            spec.fps_num = 50;
            spec.fps_den = 1;
            spec.interlaced = false;
            spec.top_field_first = false;
            spec.samples_per_frame = 960;
        } else if (name == "1080p25") {
            spec.standard = VideoStandard::HD_1080p25;
            spec.width = 1920;
            spec.height = 1080;
            spec.fps_num = 25;
            spec.fps_den = 1;
            spec.interlaced = false;
            spec.top_field_first = false;
            spec.samples_per_frame = 1920;
        } else if (name == "2160p50") {
            spec.standard = VideoStandard::UHD_2160p50;
            spec.width = 3840;
            spec.height = 2160;
            spec.fps_num = 50;
            spec.fps_den = 1;
            spec.interlaced = false;
            spec.top_field_first = false;
            spec.samples_per_frame = 960;
        } else {
            // Default broadcast EBU/Turkish TV standard: 1080i50
            spec.standard = VideoStandard::HD_1080i50;
            spec.width = 1920;
            spec.height = 1080;
            spec.fps_num = 25;
            spec.fps_den = 1;
            spec.interlaced = true;
            spec.top_field_first = true;
            spec.samples_per_frame = 1920;
        }
        return spec;
    }

    std::string StandardName() const {
        switch (standard) {
            case VideoStandard::HD_1080i50: return "1080i50";
            case VideoStandard::HD_1080p50: return "1080p50";
            case VideoStandard::HD_1080p25: return "1080p25";
            case VideoStandard::UHD_2160p50: return "2160p50";
        }
        return "1080i50";
    }
};

// SMPTE 12M Timecode (Non-Drop Frame for 25/50 fps broadcast)
struct Timecode {
    uint8_t hours = 0;
    uint8_t minutes = 0;
    uint8_t seconds = 0;
    uint8_t frames = 0;
    uint8_t fps = 25;

    static Timecode FromFrameCount(int64_t total_frames, int fps_val = 25) {
        if (fps_val <= 0) fps_val = 25;
        if (total_frames < 0) total_frames = 0;
        int64_t frames_per_day = static_cast<int64_t>(fps_val) * 3600LL * 24LL;
        total_frames %= frames_per_day;

        Timecode tc;
        tc.fps = static_cast<uint8_t>(fps_val);
        tc.frames = static_cast<uint8_t>(total_frames % fps_val);
        int64_t total_sec = total_frames / fps_val;
        tc.seconds = static_cast<uint8_t>(total_sec % 60);
        int64_t total_min = total_sec / 60;
        tc.minutes = static_cast<uint8_t>(total_min % 60);
        tc.hours = static_cast<uint8_t>((total_min / 60) % 24);
        return tc;
    }

    int64_t ToFrameCount() const {
        int f = (fps > 0) ? fps : 25;
        return ((static_cast<int64_t>(hours) * 3600LL +
                 static_cast<int64_t>(minutes) * 60LL +
                 static_cast<int64_t>(seconds)) * f) +
               static_cast<int64_t>(frames);
    }

    void Increment() {
        int f = (fps > 0) ? fps : 25;
        if (++frames >= f) {
            frames = 0;
            if (++seconds >= 60) {
                seconds = 0;
                if (++minutes >= 60) {
                    minutes = 0;
                    hours = static_cast<uint8_t>((hours + 1) % 24);
                }
            }
        }
    }

    std::string ToString() const {
        char buf[16];
        std::snprintf(buf, sizeof(buf), "%02u:%02u:%02u:%02u", hours, minutes, seconds, frames);
        return std::string(buf);
    }

    static bool TryParse(const std::string& str, Timecode& out, int fps_val = 25) {
        unsigned h = 0, m = 0, s = 0, f = 0;
        if (std::sscanf(str.c_str(), "%u:%u:%u:%u", &h, &m, &s, &f) == 4 ||
            std::sscanf(str.c_str(), "%u:%u:%u;%u", &h, &m, &s, &f) == 4) {
            out.hours = static_cast<uint8_t>(h % 24);
            out.minutes = static_cast<uint8_t>(m % 60);
            out.seconds = static_cast<uint8_t>(s % 60);
            out.frames = static_cast<uint8_t>(f % (fps_val > 0 ? fps_val : 25));
            out.fps = static_cast<uint8_t>(fps_val);
            return true;
        }
        return false;
    }

    // SMPTE RP188 / LTC BCD packed 32-bit representation (used by AJA NTV2 & DeckLink)
    uint32_t ToRp188Bcd() const {
        auto bcd = [](uint8_t v) -> uint32_t {
            return (static_cast<uint32_t>(v / 10) << 4) | static_cast<uint32_t>(v % 10);
        };
        return (bcd(hours) << 24) | (bcd(minutes) << 16) | (bcd(seconds) << 8) | bcd(frames);
    }
};

// Pre-allocated broadcast media frame (zero heap allocations on hot path, 4KB DMA-aligned)
struct MediaFrame {
    VideoFormatSpec format;
    std::vector<uint8_t, PageAlignedAllocator<uint8_t>> video_data;  // 4KB page-aligned UYVY / v210 video buffer
    std::vector<int32_t, PageAlignedAllocator<int32_t>> audio_data;  // 4KB page-aligned interleaved 32-bit PCM
    int audio_samples = 0;                // Actual valid samples per channel (1920 at 1080i50)
    Timecode timecode;
    int64_t frame_index = 0;              // Monotonic clip or capture frame index
    int64_t pts_ns = 0;                   // Monotonic engine timestamp (ns)
    FrameSource source = FrameSource::Black;
    std::string source_label;
    std::array<float, kMaxAudioChannels> audio_peak_dbfs{}; // Per-channel peak level in dBFS (-96..0)
    bool audio_shortfall = false;          // True if audio FIFO had fewer than samples_per_frame
    double decode_ms = 0.0;                // Frame decode + color conversion time in ms

    void AllocateFor(const VideoFormatSpec& spec) {
        format = spec;
        video_data.resize(spec.video_buffer_size(), 0);
        audio_data.resize(spec.audio_buffer_samples(), 0);
        audio_samples = spec.samples_per_frame;
        audio_peak_dbfs.fill(-96.0f);
    }

    void ClearToBlackAndSilence() {
        // UYVY black: U=128 (0x80), Y=16 (0x10), V=128 (0x80), Y=16 (0x10)
        if (format.pixel_format == PixelFormat::UYVY_8BIT) {
            uint8_t* p = video_data.data();
            const size_t n = video_data.size();
            for (size_t i = 0; i + 3 < n; i += 4) {
                p[i + 0] = 0x80;
                p[i + 1] = 0x10;
                p[i + 2] = 0x80;
                p[i + 3] = 0x10;
            }
        } else {
            std::memset(video_data.data(), 0, video_data.size());
        }
        std::memset(audio_data.data(), 0, audio_data.size() * sizeof(int32_t));
        audio_samples = format.samples_per_frame;
        audio_peak_dbfs.fill(-96.0f);
        source = FrameSource::Black;
    }
};

using MediaFramePtr = std::shared_ptr<MediaFrame>;

} // namespace broadcast
