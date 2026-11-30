#include "broadcast/scheduler/failsafe_generator.hpp"
#include "broadcast/core/audio_meter.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace broadcast {

namespace {

// Minimal 5x7 uppercase/digit/punctuation bitmap font for crisp broadcast OSD burn-in (slate/virtual SDI)
struct Glyph {
    char c;
    uint8_t rows[7];
};

static const Glyph kFont[] = {
    {'0', {0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E}},
    {'1', {0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E}},
    {'2', {0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F}},
    {'3', {0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E}},
    {'4', {0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02}},
    {'5', {0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E}},
    {'6', {0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E}},
    {'7', {0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08}},
    {'8', {0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E}},
    {'9', {0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C}},
    {':', {0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00}},
    {'-', {0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00}},
    {'/', {0x01, 0x01, 0x02, 0x04, 0x08, 0x10, 0x10}},
    {'.', {0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x06}},
    {' ', {0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00}},
    {'A', {0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11}},
    {'B', {0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E}},
    {'C', {0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E}},
    {'D', {0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C}},
    {'E', {0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F}},
    {'F', {0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10}},
    {'G', {0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F}},
    {'H', {0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11}},
    {'I', {0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E}},
    {'J', {0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C}},
    {'K', {0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11}},
    {'L', {0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F}},
    {'M', {0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11}},
    {'N', {0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11}},
    {'O', {0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E}},
    {'P', {0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10}},
    {'Q', {0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D}},
    {'R', {0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11}},
    {'S', {0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E}},
    {'T', {0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04}},
    {'U', {0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E}},
    {'V', {0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04}},
    {'W', {0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11}},
    {'X', {0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11}},
    {'Y', {0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04}},
    {'Z', {0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F}},
};

const Glyph* FindGlyph(char ch) {
    char up = (ch >= 'a' && ch <= 'z') ? static_cast<char>(ch - 'a' + 'A') : ch;
    for (const auto& g : kFont) {
        if (g.c == up) return &g;
    }
    return &kFont[14]; // space
}

void FillTone1kHz(MediaFrame& frame, int64_t frame_seq) {
    constexpr double kPi2 = 6.28318530717958647692;
    constexpr double kAmp = 0.12589254 * 2147483647.0; // -18 dBFS EBU R68 alignment level
    const int sr = frame.format.audio_sample_rate;
    const int ch = frame.format.audio_channels;
    const int samples = frame.format.samples_per_frame;
    frame.audio_samples = samples;

    std::memset(frame.audio_data.data(), 0, frame.audio_data.size() * sizeof(int32_t));
    int64_t base_sample = frame_seq * samples;
    for (int s = 0; s < samples; ++s) {
        double phase = kPi2 * 1000.0 * static_cast<double>(base_sample + s) / static_cast<double>(sr);
        int32_t v = static_cast<int32_t>(std::sin(phase) * kAmp);
        int32_t* row = frame.audio_data.data() + static_cast<size_t>(s) * static_cast<size_t>(ch);
        if (ch >= 1) row[0] = v;
        if (ch >= 2) row[1] = v;
    }
    ComputeAudioPeakDbfs(frame);
}

void SetUyvyRect(MediaFrame& frame, int x0, int y0, int w, int h, uint8_t yv, uint8_t uv, uint8_t vv) {
    int width = frame.format.width;
    int height = frame.format.height;
    size_t stride = frame.format.video_line_stride();
    int x1 = std::min(width, x0 + w) & ~1;
    x0 = std::max(0, x0) & ~1;
    int y1 = std::min(height, y0 + h);
    y0 = std::max(0, y0);

    for (int y = y0; y < y1; ++y) {
        uint8_t* row = frame.video_data.data() + static_cast<size_t>(y) * stride;
        for (int x = x0; x < x1; x += 2) {
            uint8_t* p = row + static_cast<size_t>(x) * 2;
            p[0] = uv;
            p[1] = yv;
            p[2] = vv;
            p[3] = yv;
        }
    }
}

} // namespace

void FailsafeGenerator::DrawBannerTextUyvy(MediaFrame& frame, int x, int y, int scale, const std::string& text) {
    if (text.empty()) return;
    int char_w = 6 * scale;
    int char_h = 7 * scale;
    int pad = scale * 2;
    int box_w = static_cast<int>(text.size()) * char_w + pad * 2;
    int box_h = char_h + pad * 2;

    // Semi-solid broadcast dark box
    SetUyvyRect(frame, x - pad, y - pad, box_w, box_h, 24, 128, 128);

    for (size_t i = 0; i < text.size(); ++i) {
        const Glyph* g = FindGlyph(text[i]);
        int cx = x + static_cast<int>(i) * char_w;
        for (int r = 0; r < 7; ++r) {
            uint8_t bits = g->rows[r];
            for (int c = 0; c < 5; ++c) {
                if (bits & (1u << (4 - c))) {
                    SetUyvyRect(frame, cx + c * scale, y + r * scale, std::max(2, scale), scale, 235, 128, 128);
                }
            }
        }
    }
}

void FailsafeGenerator::FillEbuColorBars(MediaFrame& frame, bool include_tone, int64_t frame_seq, const std::string& banner_text) {
    // 8 standard EBU 75% color bars (BT.709 Y, Cb/U, Cr/V):
    // White, Yellow, Cyan, Green, Magenta, Red, Blue, Black
    static const uint8_t kBars[8][3] = {
        {180, 128, 128}, // 75% White
        {168,  44, 136}, // Yellow
        {145, 147,  44}, // Cyan
        {133,  63,  52}, // Green
        { 63, 193, 204}, // Magenta
        { 51, 109, 212}, // Red
        { 28, 212, 120}, // Blue
        { 16, 128, 128}  // Black
    };

    const int w = frame.format.width;
    const int h = frame.format.height;
    const int bar_w = w / 8;
    const size_t stride = frame.format.video_line_stride();

    for (int y = 0; y < h; ++y) {
        uint8_t* row = frame.video_data.data() + static_cast<size_t>(y) * stride;
        for (int x = 0; x < w; x += 2) {
            int idx = std::min(7, x / bar_w);
            uint8_t* p = row + static_cast<size_t>(x) * 2;
            p[0] = kBars[idx][1]; // U
            p[1] = kBars[idx][0]; // Y0
            p[2] = kBars[idx][2]; // V
            p[3] = kBars[idx][0]; // Y1
        }
    }

    // Animated broadcast motion marker bar (confirms live motion / no freeze!)
    int marker_x = static_cast<int>((frame_seq * 24) % std::max(1, w - 120));
    SetUyvyRect(frame, marker_x, h - 72, 120, 28, 235, 128, 128);

    if (!banner_text.empty()) {
        DrawBannerTextUyvy(frame, 80, 80, 5, banner_text);
    }

    if (include_tone) {
        FillTone1kHz(frame, frame_seq);
    } else {
        std::memset(frame.audio_data.data(), 0, frame.audio_data.size() * sizeof(int32_t));
        frame.audio_samples = frame.format.samples_per_frame;
        frame.audio_peak_dbfs.fill(-96.0f);
    }

    frame.source = FrameSource::FailsafeBars;
}

void FailsafeGenerator::FillBlack(MediaFrame& frame) {
    frame.ClearToBlackAndSilence();
}

void FailsafeGenerator::FillSlate(MediaFrame& frame, const std::string& title, const std::string& subtitle, int64_t frame_seq) {
    // Deep broadcast navy slate background (Y=36, U=168, V=112)
    SetUyvyRect(frame, 0, 0, frame.format.width, frame.format.height, 36, 168, 112);

    // Top accent bar
    SetUyvyRect(frame, 0, 0, frame.format.width, 18, 82, 90, 240);

    // Animated pulse bar
    int pulse_x = static_cast<int>((frame_seq * 28) % std::max(1, frame.format.width - 160));
    SetUyvyRect(frame, pulse_x, frame.format.height - 60, 160, 20, 235, 128, 128);

    DrawBannerTextUyvy(frame, 120, 360, 7, title);
    if (!subtitle.empty()) {
        DrawBannerTextUyvy(frame, 120, 480, 5, subtitle);
    }

    std::memset(frame.audio_data.data(), 0, frame.audio_data.size() * sizeof(int32_t));
    frame.audio_samples = frame.format.samples_per_frame;
    frame.audio_peak_dbfs.fill(-96.0f);
    frame.source = FrameSource::FailsafeSlate;
}

} // namespace broadcast
