#pragma once

#include "broadcast/core/types.hpp"

#include <algorithm>
#include <cmath>
#include <cstdint>

namespace broadcast {

inline void ComputeAudioPeakDbfs(MediaFrame& frame) {
    const int channels = std::min(frame.format.audio_channels, kMaxAudioChannels);
    const int samples = frame.audio_samples;
    frame.audio_peak_dbfs.fill(-96.0f);
    if (channels <= 0 || samples <= 0 || frame.audio_data.empty()) return;

    std::array<uint32_t, kMaxAudioChannels> peaks{};
    const int32_t* ptr = frame.audio_data.data();
    const size_t total = static_cast<size_t>(samples) * static_cast<size_t>(channels);
    if (total > frame.audio_data.size()) return;

    for (int s = 0; s < samples; ++s) {
        const int32_t* row = ptr + static_cast<size_t>(s) * static_cast<size_t>(channels);
        for (int c = 0; c < channels; ++c) {
            int64_t val = row[c];
            uint32_t mag = static_cast<uint32_t>(val < 0 ? -val : val);
            if (mag > peaks[c]) peaks[c] = mag;
        }
    }

    constexpr double kFullScale = 2147483647.0;
    for (int c = 0; c < channels; ++c) {
        if (peaks[c] == 0) {
            frame.audio_peak_dbfs[c] = -96.0f;
        } else {
            double db = 20.0 * std::log10(static_cast<double>(peaks[c]) / kFullScale);
            frame.audio_peak_dbfs[c] = static_cast<float>(std::clamp(db, -96.0, 0.0));
        }
    }
}

} // namespace broadcast
