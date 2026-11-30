#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/io/aja_ntv2_backend.hpp"
#include "broadcast/io/decklink_backend.hpp"
#include "broadcast/io/virtual_backend.hpp"

#ifdef BROADCAST_ENABLE_AJA
#include "ntv2card.h"
#include "ntv2devicescanner.h"
#include "ntv2devicefeatures.h"
#include "ntv2utils.h"
#endif

#include <algorithm>
#include <cctype>

namespace broadcast {

std::unique_ptr<IVideoIOBackend> CreateVideoIOBackend(const std::string& backend_type) {
    std::string lower = backend_type;
    std::transform(lower.begin(), lower.end(), lower.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });

    if (lower == "aja" || lower == "ntv2") {
        return std::make_unique<AjaNtv2Backend>();
    }
    if (lower == "decklink" || lower == "blackmagic" || lower == "bmd") {
        return std::make_unique<DeckLinkBackend>();
    }
    return std::make_unique<VirtualVideoIOBackend>();
}

std::vector<DetectedDeviceInfo> EnumerateVideoDevices() {
    std::vector<DetectedDeviceInfo> out;

#ifdef BROADCAST_ENABLE_AJA
    CNTV2DeviceScanner scanner;
    const size_t count = scanner.GetNumDevices();
    for (size_t i = 0; i < count; ++i) {
        CNTV2Card card;
        if (!CNTV2DeviceScanner::GetDeviceAtIndex(static_cast<UWord>(i), card)) continue;
        DetectedDeviceInfo info;
        info.backend = "aja";
        info.device_index = static_cast<int>(i);
        info.display_name = card.GetDisplayName();
        std::string serial;
        if (card.GetSerialNumberString(serial)) {
            info.serial_number = serial;
        }
        info.bidirectional_sdi = card.features().HasBiDirectionalSDI();
        int n_ports = static_cast<int>(std::max(card.features().GetNumVideoInputs(), card.features().GetNumVideoOutputs()));
        if (n_ports <= 0) n_ports = 4;
        info.num_sdi_ports = n_ports;

        for (int p = 0; p < n_ports && p < 8; ++p) {
            SdiPortInfo pi;
            pi.port_number = p + 1;
            NTV2Channel ch = static_cast<NTV2Channel>(p);
            bool is_tx = false;
            if (info.bidirectional_sdi) {
                card.GetSDITransmitEnable(ch, is_tx);
            } else {
                is_tx = (p < static_cast<int>(card.features().GetNumVideoOutputs()));
            }
            pi.direction = is_tx ? "OUT" : "IN";
            if (!is_tx) {
                NTV2VideoFormat in_fmt = card.GetInputVideoFormat(NTV2ChannelToInputSource(ch));
                pi.locked = (in_fmt != NTV2_FORMAT_UNKNOWN);
                pi.signal_format = pi.locked ? ::NTV2VideoFormatToString(in_fmt) : "No Signal";
            } else {
                NTV2VideoFormat out_fmt = NTV2_FORMAT_UNKNOWN;
                card.GetVideoFormat(out_fmt, ch);
                pi.locked = true;
                pi.signal_format = (out_fmt != NTV2_FORMAT_UNKNOWN) ? ::NTV2VideoFormatToString(out_fmt) : "Active Out";
            }
            info.ports.push_back(std::move(pi));
        }
        card.Close();
        out.push_back(std::move(info));
    }
#endif

    // Always list VirtualSDI as a test/fallback option
    DetectedDeviceInfo vdev;
    vdev.backend = "virtual";
    vdev.device_index = 0;
    vdev.display_name = "Virtual Broadcast SDI (Test/Simülasyon)";
    vdev.serial_number = "VIRTUAL-1080I50";
    vdev.num_sdi_ports = 4;
    vdev.bidirectional_sdi = true;
    vdev.ports = {
        SdiPortInfo{1, "OUT", "Program Out", "1080i50", true},
        SdiPortInfo{2, "OUT", "Mirror Out", "1080i50", true},
        SdiPortInfo{3, "IN", "Virtual Live In", "1080i50", true},
        SdiPortInfo{4, "IN", "Secondary In", "No Signal", false}
    };
    out.push_back(std::move(vdev));

    return out;
}

} // namespace broadcast
