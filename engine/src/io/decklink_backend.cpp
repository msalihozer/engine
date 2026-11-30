#include "broadcast/io/decklink_backend.hpp"
#include "broadcast/core/audio_meter.hpp"
#include "broadcast/core/logger.hpp"

#ifdef BROADCAST_ENABLE_DECKLINK
#include <combaseapi.h>
#include "DeckLinkAPI_h.h"
#endif

#include <cstring>

namespace broadcast {

struct DeckLinkBackend::Impl {
#ifdef BROADCAST_ENABLE_DECKLINK
    IDeckLink* device = nullptr;
    IDeckLinkOutput* output = nullptr;
    IDeckLinkInput* input = nullptr;
    BMDDisplayMode mode = bmdModeHD1080i50;
    BMDTimeValue frame_duration = 1000;
    BMDTimeScale time_scale = 25000;
    int64_t scheduled_frames = 0;
    bool com_initialized = false;
#endif
};

DeckLinkBackend::DeckLinkBackend() : impl_(std::make_unique<Impl>()) {}

DeckLinkBackend::~DeckLinkBackend() {
    Shutdown();
}

bool DeckLinkBackend::Initialize(const EngineConfig& config, std::shared_ptr<FramePool> pool, std::string* error_out) {
    config_ = config;
    pool_ = std::move(pool);

#ifndef BROADCAST_ENABLE_DECKLINK
    std::string msg = "Blackmagic DeckLink backend was not enabled at compile time. "
                      "Place DeckLink SDK headers in third_party/decklink and rebuild with -DENABLE_DECKLINK=ON.";
    if (error_out) *error_out = msg;
    BC_LOG_ERROR("DeckLink", msg);
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.backend_name = "Blackmagic DeckLink";
    status_.last_error = msg;
    return false;
#else
    if (SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED))) {
        impl_->com_initialized = true;
    }

    IDeckLinkIterator* iter = nullptr;
    if (FAILED(CoCreateInstance(CLSID_CDeckLinkIterator, nullptr, CLSCTX_ALL, IID_IDeckLinkIterator, reinterpret_cast<void**>(&iter))) || !iter) {
        if (error_out) *error_out = "Blackmagic Desktop Video driver / DeckLink COM iterator not available";
        return false;
    }

    IDeckLink* dl = nullptr;
    int idx = 0;
    while (iter->Next(&dl) == S_OK) {
        if (idx == config_.device_index) {
            impl_->device = dl;
            break;
        }
        dl->Release();
        idx++;
    }
    iter->Release();

    if (!impl_->device) {
        if (error_out) *error_out = "DeckLink device not found at index " + std::to_string(config_.device_index);
        return false;
    }

    impl_->device->QueryInterface(IID_IDeckLinkOutput, reinterpret_cast<void**>(&impl_->output));
    impl_->device->QueryInterface(IID_IDeckLinkInput, reinterpret_cast<void**>(&impl_->input));

    switch (config_.format.standard) {
        case VideoStandard::HD_1080p50: impl_->mode = bmdModeHD1080p50; break;
        case VideoStandard::HD_1080p25: impl_->mode = bmdModeHD1080p25; break;
        case VideoStandard::UHD_2160p50: impl_->mode = bmdMode4K2160p50; break;
        case VideoStandard::HD_1080i50:
        default: impl_->mode = bmdModeHD1080i50; break;
    }

    BSTR dev_name_bstr = nullptr;
    std::string dev_name = "Blackmagic DeckLink";
    if (SUCCEEDED(impl_->device->GetDisplayName(&dev_name_bstr)) && dev_name_bstr) {
        int len = WideCharToMultiByte(CP_UTF8, 0, dev_name_bstr, -1, nullptr, 0, nullptr, nullptr);
        if (len > 1) {
            dev_name.resize(static_cast<size_t>(len - 1));
            WideCharToMultiByte(CP_UTF8, 0, dev_name_bstr, -1, dev_name.data(), len, nullptr, nullptr);
        }
        SysFreeString(dev_name_bstr);
    }

    initialized_.store(true, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_ = HardwareStatus{};
        status_.backend_name = "Blackmagic DeckLink";
        status_.device_name = dev_name;
        status_.initialized = true;
    }
    BC_LOG_INFO("DeckLink", "Initialized DeckLink device: " + dev_name);
    return true;
#endif
}

bool DeckLinkBackend::Start(OutputPullCallback on_output_pull, InputPushCallback on_input_push, std::string* error_out) {
#ifndef BROADCAST_ENABLE_DECKLINK
    if (error_out) *error_out = "DeckLink backend not compiled in";
    return false;
#else
    if (!initialized_.load(std::memory_order_acquire) || !impl_->output) {
        if (error_out) *error_out = "DeckLink output interface unavailable";
        return false;
    }
    output_cb_ = std::move(on_output_pull);
    input_cb_ = std::move(on_input_push);

    if (FAILED(impl_->output->EnableVideoOutput(impl_->mode, bmdVideoOutputRP188))) {
        if (error_out) *error_out = "DeckLink EnableVideoOutput failed";
        return false;
    }
    impl_->output->EnableAudioOutput(
        bmdAudioSampleRate48kHz,
        bmdAudioSampleType32bitInteger,
        static_cast<uint32_t>(config_.format.audio_channels),
        bmdAudioOutputStreamContinuous);

    if (impl_->input) {
        impl_->input->EnableVideoInput(impl_->mode, bmdFormat8BitYUV, bmdVideoInputEnableFormatDetection);
        impl_->input->EnableAudioInput(
            bmdAudioSampleRate48kHz,
            bmdAudioSampleType32bitInteger,
            static_cast<uint32_t>(config_.format.audio_channels));
        impl_->input->StartStreams();
    }

    impl_->output->StartScheduledPlayback(0, impl_->time_scale, 1.0);
    running_.store(true, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_.running = true;
    }
    return true;
#endif
}

void DeckLinkBackend::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel)) return;
#ifdef BROADCAST_ENABLE_DECKLINK
    if (impl_->output) {
        impl_->output->StopScheduledPlayback(0, nullptr, 0);
        impl_->output->DisableAudioOutput();
        impl_->output->DisableVideoOutput();
    }
    if (impl_->input) {
        impl_->input->StopStreams();
        impl_->input->DisableAudioInput();
        impl_->input->DisableVideoInput();
    }
#endif
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.running = false;
}

void DeckLinkBackend::Shutdown() {
    Stop();
#ifdef BROADCAST_ENABLE_DECKLINK
    if (impl_->output) { impl_->output->Release(); impl_->output = nullptr; }
    if (impl_->input) { impl_->input->Release(); impl_->input = nullptr; }
    if (impl_->device) { impl_->device->Release(); impl_->device = nullptr; }
    if (impl_->com_initialized) { CoUninitialize(); impl_->com_initialized = false; }
#endif
    initialized_.store(false, std::memory_order_release);
}

bool DeckLinkBackend::SetBypassRelay(bool engage) {
    // DeckLink cards rely on external bypass relay / Duo/Quad routing
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.bypass_relay_engaged = engage;
    return true;
}

HardwareStatus DeckLinkBackend::GetStatus() const {
    std::lock_guard<std::mutex> lock(status_mutex_);
    return status_;
}

} // namespace broadcast
