#pragma once

#include "broadcast/core/types.hpp"

#include <cstdint>
#include <string>
#include <vector>

namespace broadcast {

struct ClipMetadata {
    std::string file_path;
    std::string file_name;
    uint64_t file_size_bytes = 0;
    std::string container_format;
    std::string video_codec;
    int width = 0;
    int height = 0;
    int fps_num = 25;
    int fps_den = 1;
    bool interlaced = false;
    int audio_streams = 0;
    int total_audio_channels = 0;
    int audio_sample_rate = 0;
    int64_t duration_frames = 0;
    double duration_seconds = 0.0;
    Timecode start_timecode;
    bool broadcast_compliant = false;
    std::string compliance_note;
    bool valid = false;
    std::string error;
};

class MxfProbe {
public:
    static ClipMetadata ProbeFile(const std::string& path);
    static std::vector<ClipMetadata> ScanDirectory(const std::string& dir_path, bool mxf_only = true);
};

} // namespace broadcast
