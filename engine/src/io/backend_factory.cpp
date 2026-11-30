#include "broadcast/io/video_io_backend.hpp"
#include "broadcast/io/aja_ntv2_backend.hpp"
#include "broadcast/io/decklink_backend.hpp"
#include "broadcast/io/virtual_backend.hpp"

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

} // namespace broadcast
