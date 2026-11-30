#pragma once

#include "broadcast/core/types.hpp"

#include <cstdint>
#include <string>

namespace broadcast {

// Zero-dependency broadcast test & failsafe signal generator (UYVY 4:2:2 BT.709 + 48kHz EBU 1kHz tone).
class FailsafeGenerator {
public:
    static void FillEbuColorBars(MediaFrame& frame, bool include_tone, int64_t frame_seq, const std::string& banner_text = "");
    static void FillBlack(MediaFrame& frame);
    static void FillSlate(MediaFrame& frame, const std::string& title, const std::string& subtitle, int64_t frame_seq);
    static void DrawBannerTextUyvy(MediaFrame& frame, int x, int y, int scale, const std::string& text);
};

} // namespace broadcast
