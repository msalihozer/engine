#include "broadcast/io/aja_ntv2_backend.hpp"
#include "broadcast/core/audio_meter.hpp"
#include "broadcast/core/logger.hpp"

#ifdef BROADCAST_ENABLE_AJA
#include "ntv2card.h"
#include "ntv2devicescanner.h"
#include "ntv2devicefeatures.h"
#include "ntv2utils.h"
#include "ntv2rp188.h"
#endif

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <avrt.h>
#endif

#include <chrono>
#include <cstring>

namespace broadcast {

namespace {
#ifdef _WIN32
constexpr uint32_t kLiveSdiShmMagic = 0x53444933u; // 'SDI3'
constexpr size_t kLiveSdiMaxVideoBytes = 1920u * 1080u * 4u; // Covers 8-bit UYVY (4.14 MB) & 10-bit V210 (5.53 MB)
constexpr size_t kLiveSdiMaxAudioBytes = 2048u * 16u * sizeof(int32_t); // Up to 16ch 48kHz @ 25fps

struct LiveSdiShmSlot {
    uint64_t frame_seq;
    uint32_t video_bytes;
    uint32_t audio_samples;
    uint32_t audio_channels;
    uint32_t reserved;
    uint8_t video_data[kLiveSdiMaxVideoBytes];
    uint8_t audio_data[kLiveSdiMaxAudioBytes];
};

struct LiveSdiShmBlock {
    uint32_t magic;
    uint32_t version;
    std::atomic<uint32_t> active_slot;
    std::atomic<uint32_t> sdi_locked;
    std::atomic<uint64_t> frame_seq;
    uint32_t width;
    uint32_t height;
    LiveSdiShmSlot slots[2];
};
#endif
} // namespace

struct AjaNtv2Backend::Impl {
#ifdef BROADCAST_ENABLE_AJA
    CNTV2Card card;
    NTV2Channel playout_channel = NTV2_CHANNEL1;
    NTV2Channel playout_mirror_channel = NTV2_CHANNEL2;
    NTV2Channel capture_channel = NTV2_CHANNEL3;
    NTV2Channel capture_secondary_channel = NTV2_CHANNEL4;
    NTV2AudioSystem playout_audio_sys = NTV2_AUDIOSYSTEM_1;
    NTV2AudioSystem capture_audio_sys = NTV2_AUDIOSYSTEM_3;
    NTV2VideoFormat ntv2_format = NTV2_FORMAT_1080i_5000;
    NTV2FrameBufferFormat ntv2_fbf = NTV2_FBF_8BIT_YCBCR;
    bool stream_acquired = false;
    uint32_t app_signature = NTV2_FOURCC('B', 'C', 'P', 'O');
    int32_t app_pid = 0;
#endif
    bool has_mirror_output = false;
    bool has_capture_channel = false;
    bool has_secondary_input = false;
    bool shared_live_publisher = false;
    bool shared_live_subscriber = false;
#ifdef _WIN32
    HANDLE live_shm_handle = nullptr;
    LiveSdiShmBlock* live_shm = nullptr;
#endif
};

AjaNtv2Backend::AjaNtv2Backend() : impl_(std::make_unique<Impl>()) {}

AjaNtv2Backend::~AjaNtv2Backend() {
    Shutdown();
}

bool AjaNtv2Backend::Initialize(const EngineConfig& config, std::shared_ptr<FramePool> pool, std::string* error_out) {
    config_ = config;
    pool_ = std::move(pool);

#ifndef BROADCAST_ENABLE_AJA
    std::string msg = "AJA NTV2 backend was not enabled at compile time. "
                      "Place libajantv2 in third_party/libajantv2 and rebuild with -DENABLE_AJA=ON.";
    if (error_out) *error_out = msg;
    BC_LOG_ERROR("AjaNtv2", msg);
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.backend_name = "AJA NTV2";
    status_.last_error = msg;
    return false;
#else
    if (!CNTV2DeviceScanner::GetDeviceAtIndex(static_cast<UWord>(config_.device_index), impl_->card)) {
        std::string msg = "AJA device not found at index " + std::to_string(config_.device_index);
        if (error_out) *error_out = msg;
        BC_LOG_ERROR("AjaNtv2", msg);
        return false;
    }

    if (!impl_->card.IsDeviceReady(false)) {
        std::string msg = "AJA device is not ready (check driver & PCIe connection)";
        if (error_out) *error_out = msg;
        BC_LOG_ERROR("AjaNtv2", msg);
        return false;
    }

    // Map config channels (1-based -> NTV2Channel 0-based)
    // Broadcast Corvid44 standard: SDI 1 & SDI 2 = OUT (Program + Dual Mirror), SDI 3 & SDI 4 = IN
    impl_->playout_channel = static_cast<NTV2Channel>(std::max(0, config_.sdi_output_channel - 1));
    impl_->playout_mirror_channel = static_cast<NTV2Channel>(std::max(0, config_.sdi_output_mirror_channel - 1));
    impl_->capture_channel = static_cast<NTV2Channel>(std::max(0, config_.sdi_input_channel - 1));
    impl_->capture_secondary_channel = static_cast<NTV2Channel>(std::max(0, config_.sdi_input_secondary_channel - 1));

    const UWord num_sdi = static_cast<UWord>(impl_->card.features().GetNumVideoOutputs() +
                                             impl_->card.features().GetNumVideoInputs());
    (void)num_sdi;
    impl_->has_mirror_output = (config_.sdi_output_mirror_channel > 0 &&
                                impl_->playout_mirror_channel != impl_->playout_channel &&
                                impl_->playout_mirror_channel != impl_->capture_channel);
    impl_->has_capture_channel = (config_.sdi_input_channel > 0 &&
                                  impl_->capture_channel != impl_->playout_channel);
    impl_->has_secondary_input = (config_.sdi_input_secondary_channel > 0 &&
                                  impl_->capture_secondary_channel != impl_->playout_channel &&
                                  impl_->capture_secondary_channel != impl_->playout_mirror_channel &&
                                  impl_->capture_secondary_channel != impl_->capture_channel);

    impl_->playout_audio_sys = ::NTV2ChannelToAudioSystem(impl_->playout_channel);
    impl_->capture_audio_sys = ::NTV2ChannelToAudioSystem(impl_->capture_channel);

    // Map broadcast video standard
    switch (config_.format.standard) {
        case VideoStandard::HD_1080p50: impl_->ntv2_format = NTV2_FORMAT_1080p_5000_A; break;
        case VideoStandard::HD_1080p25: impl_->ntv2_format = NTV2_FORMAT_1080p_2500; break;
        case VideoStandard::UHD_2160p50: impl_->ntv2_format = NTV2_FORMAT_4x1920x1080p_5000; break;
        case VideoStandard::HD_1080i50:
        default: impl_->ntv2_format = NTV2_FORMAT_1080i_5000; break;
    }

    impl_->ntv2_fbf = (config_.format.pixel_format == PixelFormat::V210_10BIT)
                          ? NTV2_FBF_10BIT_YCBCR
                          : NTV2_FBF_8BIT_YCBCR;

    const NTV2Standard ntv2_std = ::GetNTV2StandardFromVideoFormat(impl_->ntv2_format);

    impl_->shared_live_publisher = (impl_->has_capture_channel && !config_.shared_live_input_shm.empty());
    impl_->shared_live_subscriber = (!impl_->has_capture_channel && !config_.shared_live_input_shm.empty());

    const bool shared_mode = config_.shared_card_mode;
    const bool is_clock_master = !shared_mode || config_.card_clock_master;

#ifdef _WIN32
    impl_->app_pid = static_cast<int32_t>(GetCurrentProcessId());
#else
    impl_->app_pid = 1;
#endif

    if (!shared_mode) {
        // Exclusive single-channel mode: take full card ownership & wipe stale routing
        ULWord prev_sig = 0;
        int32_t prev_pid = 0;
        impl_->card.GetStreamingApplication(prev_sig, prev_pid);
        if (prev_sig != 0 || prev_pid != 0) {
            char sig_str[5] = {
                static_cast<char>((prev_sig >> 24) & 0xFF),
                static_cast<char>((prev_sig >> 16) & 0xFF),
                static_cast<char>((prev_sig >> 8) & 0xFF),
                static_cast<char>(prev_sig & 0xFF),
                '\0'
            };
            BC_LOG_WARN("AjaNtv2", "Previous AJA card owner detected: sig='" + std::string(sig_str) +
                                   "' pid=" + std::to_string(prev_pid) + " — taking exclusive OEM control.");
        }
        impl_->stream_acquired = impl_->card.AcquireStreamForApplication(impl_->app_signature, impl_->app_pid);
        if (!impl_->stream_acquired) {
            BC_LOG_WARN("AjaNtv2", "AcquireStreamForApplication returned false (another app holds stream lock); forcing OEM task mode.");
        }

        for (int ch = 0; ch < 4; ++ch) {
            impl_->card.AutoCirculateStop(static_cast<NTV2Channel>(ch));
        }
        NTV2ChannelSet prev_enabled;
        if (impl_->card.GetEnabledChannels(prev_enabled) && !prev_enabled.empty()) {
            impl_->card.DisableChannels(prev_enabled);
        }

        impl_->card.SetTaskMode(NTV2_OEM_TASKS);
        impl_->card.SetMultiFormatMode(true);
        impl_->card.ClearRouting();

        if (impl_->card.features().HasSDIRelays()) {
            impl_->card.SetSDIWatchdogEnable(false, 0);
            impl_->card.SetSDIWatchdogEnable(false, 1);
            BC_LOG_INFO("AjaNtv2", "Hardware SDI bypass relays detected; watchdog auto-bypass disabled.");
        }
    } else {
        // Multi-channel shared Corvid44 mode (e.g. HD on SDI1 + WAY on SDI2):
        // NEVER clear routing or stop/disable OTHER channels! Touch ONLY our own channel!
        BC_LOG_INFO("AjaNtv2", "Shared Corvid44 multi-channel mode active (Out=SDI" +
                               std::to_string(config_.sdi_output_channel) +
                               ", ClockMaster=" + std::string(is_clock_master ? "true" : "false") +
                               ", LiveIn=" + (impl_->has_capture_channel ? ("SDI" + std::to_string(config_.sdi_input_channel))
                                                                         : (impl_->shared_live_subscriber ? "SHM" : "NONE")) + ").");
        impl_->card.AutoCirculateStop(impl_->playout_channel);
        if (impl_->has_capture_channel) {
            impl_->card.AutoCirculateStop(impl_->capture_channel);
        }
        NTV2TaskMode cur_mode = NTV2_STANDARD_TASKS;
        if (!impl_->card.GetTaskMode(cur_mode) || cur_mode != NTV2_OEM_TASKS) {
            impl_->card.SetTaskMode(NTV2_OEM_TASKS);
        }
        bool cur_mf = false;
        if (!impl_->card.GetMultiFormatMode(cur_mf) || !cur_mf) {
            impl_->card.SetMultiFormatMode(true);
        }
        if (is_clock_master && impl_->card.features().HasSDIRelays()) {
            impl_->card.SetSDIWatchdogEnable(false, 0);
            impl_->card.SetSDIWatchdogEnable(false, 1);
        }
    }

    // ------------------------------------------------------------------------
    // Configure Playout Channel (FrameStore -> SDI Out, e.g. Corvid44 SDI 1 or SDI 2)
    // ------------------------------------------------------------------------
    impl_->card.EnableChannel(impl_->playout_channel);
    impl_->card.SetMode(impl_->playout_channel, NTV2_MODE_DISPLAY);
    impl_->card.SetVANCMode(NTV2_VANCMODE_OFF, impl_->playout_channel);
    impl_->card.SetVANCShiftMode(impl_->playout_channel, NTV2_VANCDATA_NORMAL);
    impl_->card.SetVideoFormat(impl_->ntv2_format, false, false, impl_->playout_channel);
    impl_->card.SetFrameBufferFormat(impl_->playout_channel, impl_->ntv2_fbf);
    impl_->card.SubscribeOutputVerticalEvent(impl_->playout_channel);

    // Configure Reference / Genlock ONLY on clock master (Channel 1 HD); Channel 2 (WAY) reads active ref cleanly!
    NTV2ReferenceSource ref = NTV2_REFERENCE_FREERUN;
    const NTV2VideoFormat ref_fmt_init = impl_->card.GetReferenceVideoFormat();
    const NTV2FrameRate play_fam = ::GetFrameRateFamily(::GetNTV2FrameRateFromVideoFormat(impl_->ntv2_format));
    bool ref_rate_match_init = true;

    if (is_clock_master) {
        if (config_.reference_source == "external") {
            ref = NTV2_REFERENCE_EXTERNAL;
        } else if (config_.reference_source == "sdi_in" && impl_->has_capture_channel) {
            ref = ::NTV2InputSourceToReferenceSource(::NTV2ChannelToInputSource(impl_->capture_channel));
        }
        impl_->card.SetReference(ref);

        if (ref == NTV2_REFERENCE_EXTERNAL) {
            if (ref_fmt_init == NTV2_FORMAT_UNKNOWN) {
                BC_LOG_WARN("GenlockHealth", "External Genlock BNC signal NOT detected; switching to FreeRun so SDI output stays clean.");
                impl_->card.SetReference(NTV2_REFERENCE_FREERUN);
                ref = NTV2_REFERENCE_FREERUN;
            } else {
                const NTV2FrameRate ref_fam = ::GetFrameRateFamily(::GetNTV2FrameRateFromVideoFormat(ref_fmt_init));
                if (ref_fam != play_fam) {
                    ref_rate_match_init = false;
                    BC_LOG_ERROR("GenlockHealth", "EXTERNAL REFERENCE RATE MISMATCH! Ref=" +
                                                  ::NTV2VideoFormatToString(ref_fmt_init) + " vs Playout=" +
                                                  ::NTV2VideoFormatToString(impl_->ntv2_format) +
                                                  " — switching to FreeRun to prevent mid-clip glitches!");
                    impl_->card.SetReference(NTV2_REFERENCE_FREERUN);
                    ref = NTV2_REFERENCE_FREERUN;
                }
            }
        }
    } else {
        impl_->card.GetReference(ref);
        if (ref != NTV2_REFERENCE_FREERUN && ref_fmt_init != NTV2_FORMAT_UNKNOWN) {
            const NTV2FrameRate ref_fam = ::GetFrameRateFamily(::GetNTV2FrameRateFromVideoFormat(ref_fmt_init));
            ref_rate_match_init = (ref_fam == play_fam);
        }
    }
    NTV2ReferenceSource active_ref = ref;
    impl_->card.GetReference(active_ref);
    BC_LOG_INFO("GenlockHealth", "Reference active=" + ::NTV2ReferenceSourceToString(active_ref, true) +
                                 " RefBNC=" + (ref_fmt_init != NTV2_FORMAT_UNKNOWN ? ::NTV2VideoFormatToString(ref_fmt_init) : std::string("No Signal")) +
                                 " RateMatch=" + (ref_rate_match_init ? "OK" : "MISMATCH"));

    if (impl_->card.features().HasBiDirectionalSDI()) {
        impl_->card.SetSDITransmitEnable(impl_->playout_channel, true);
    }
    const bool is_3g = (config_.format.standard == VideoStandard::HD_1080p50);
    impl_->card.SetSDIOut3GEnable(impl_->playout_channel, is_3g);
    impl_->card.SetSDIOut3GbEnable(impl_->playout_channel, false);
    impl_->card.SetSDIOutLevelAtoLevelBConversion(static_cast<UWord>(impl_->playout_channel), false);
    impl_->card.SetSDIOutRGBLevelAConversion(static_cast<UWord>(impl_->playout_channel), false);
    impl_->card.SetSDIOutputStandard(impl_->playout_channel, ntv2_std);
    impl_->card.SetRP188Mode(impl_->playout_channel, NTV2_RP188_OUTPUT);
    impl_->card.SetRP188SourceFilter(impl_->playout_channel, 0);
    impl_->card.DisableRP188Bypass(impl_->playout_channel);

    // Configure Playout Embedded Audio (48kHz 8/16ch, 24/32-bit PCM)
    impl_->card.SetNumberAudioChannels(static_cast<ULWord>(config_.format.audio_channels), impl_->playout_audio_sys);
    impl_->card.SetAudioRate(NTV2_AUDIO_48K, impl_->playout_audio_sys);
    impl_->card.SetAudioBufferSize(NTV2_AUDIO_BUFFER_BIG, impl_->playout_audio_sys);
    impl_->card.SetAudio20BitMode(impl_->playout_audio_sys, false);
    impl_->card.SetAudioOutputEraseMode(impl_->playout_audio_sys, false);
    impl_->card.SetAudioLoopBack(NTV2_AUDIO_LOOPBACK_OFF, impl_->playout_audio_sys);
    impl_->card.SetSDIOutputAudioSystem(impl_->playout_channel, impl_->playout_audio_sys);
    impl_->card.SetSDIOutputDS2AudioSystem(impl_->playout_channel, impl_->playout_audio_sys);
    impl_->card.SetSDIOutputAudioEnabled(impl_->playout_channel, true);

    // Route FrameStore -> SDI Output 1 (crosspoint)
    const bool routed_out = impl_->card.Connect(
        GetSDIOutputInputXpt(impl_->playout_channel, false),
        GetFrameStoreOutputXptFromChannel(impl_->playout_channel, false, false));
    if (!routed_out) {
        BC_LOG_WARN("AjaNtv2", "Connect(SDI Out 1, FrameStore Out) returned false.");
    }

    // ------------------------------------------------------------------------
    // Configure Mirror Playout Output (e.g. Corvid44 SDI 2 = OUT mirror of Program)
    // ------------------------------------------------------------------------
    if (impl_->has_mirror_output) {
        if (impl_->card.features().HasBiDirectionalSDI()) {
            impl_->card.SetSDITransmitEnable(impl_->playout_mirror_channel, true);
        }
        impl_->card.SetSDIOut3GEnable(impl_->playout_mirror_channel, is_3g);
        impl_->card.SetSDIOut3GbEnable(impl_->playout_mirror_channel, false);
        impl_->card.SetSDIOutLevelAtoLevelBConversion(static_cast<UWord>(impl_->playout_mirror_channel), false);
        impl_->card.SetSDIOutRGBLevelAConversion(static_cast<UWord>(impl_->playout_mirror_channel), false);
        impl_->card.SetSDIOutputStandard(impl_->playout_mirror_channel, ntv2_std);
        impl_->card.SetRP188Mode(impl_->playout_mirror_channel, NTV2_RP188_OUTPUT);
        impl_->card.SetRP188SourceFilter(impl_->playout_mirror_channel, 0);
        impl_->card.DisableRP188Bypass(impl_->playout_mirror_channel);
        impl_->card.SetSDIOutputAudioSystem(impl_->playout_mirror_channel, impl_->playout_audio_sys);
        impl_->card.SetSDIOutputDS2AudioSystem(impl_->playout_mirror_channel, impl_->playout_audio_sys);
        impl_->card.SetSDIOutputAudioEnabled(impl_->playout_mirror_channel, true);
        impl_->card.Connect(
            GetSDIOutputInputXpt(impl_->playout_mirror_channel, false),
            GetFrameStoreOutputXptFromChannel(impl_->playout_channel, false, false));
    }

    // ------------------------------------------------------------------------
    // Configure Capture Channels (Corvid44 SDI 3 & SDI 4 = IN)
    // ------------------------------------------------------------------------
    if (impl_->has_capture_channel) {
        impl_->card.EnableChannel(impl_->capture_channel);
        if (impl_->card.features().HasBiDirectionalSDI()) {
            impl_->card.SetSDITransmitEnable(impl_->capture_channel, false);
        }
        impl_->card.SetMode(impl_->capture_channel, NTV2_MODE_CAPTURE);
        impl_->card.SetVANCMode(NTV2_VANCMODE_OFF, impl_->capture_channel);
        impl_->card.SetVANCShiftMode(impl_->capture_channel, NTV2_VANCDATA_NORMAL);
        impl_->card.SetVideoFormat(impl_->ntv2_format, false, false, impl_->capture_channel);
        impl_->card.SetFrameBufferFormat(impl_->capture_channel, impl_->ntv2_fbf);
        impl_->card.SubscribeInputVerticalEvent(impl_->capture_channel);

        impl_->card.SetNumberAudioChannels(static_cast<ULWord>(config_.format.audio_channels), impl_->capture_audio_sys);
        impl_->card.SetAudioRate(NTV2_AUDIO_48K, impl_->capture_audio_sys);
        impl_->card.SetAudioBufferSize(NTV2_AUDIO_BUFFER_BIG, impl_->capture_audio_sys);
        impl_->card.SetAudioLoopBack(NTV2_AUDIO_LOOPBACK_OFF, impl_->capture_audio_sys);
        impl_->card.SetAudioSystemInputSource(impl_->capture_audio_sys, NTV2_AUDIO_EMBEDDED,
                                              NTV2ChannelToEmbeddedAudioInput(impl_->capture_channel));

        impl_->card.Connect(
            GetFrameStoreInputXptFromChannel(impl_->capture_channel, false),
            GetSDIInputOutputXptFromChannel(impl_->capture_channel, false));
    }

    if (impl_->has_secondary_input) {
        // Explicitly set SDI 4 to Receive (IN) so bidirectional spigot never drives output onto input cable
        if (impl_->card.features().HasBiDirectionalSDI()) {
            impl_->card.SetSDITransmitEnable(impl_->capture_secondary_channel, false);
        }
        impl_->card.SetMode(impl_->capture_secondary_channel, NTV2_MODE_CAPTURE);
    }

    initialized_.store(true, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_ = HardwareStatus{};
        status_.backend_name = "AJA NTV2";
        status_.device_name = impl_->card.GetDisplayName();
        status_.initialized = true;
        status_.genlock_locked = (active_ref == NTV2_REFERENCE_FREERUN) || (ref_fmt_init != NTV2_FORMAT_UNKNOWN && ref_rate_match_init);
        status_.reference_source_active = ::NTV2ReferenceSourceToString(active_ref, true);
        status_.reference_format = (ref_fmt_init != NTV2_FORMAT_UNKNOWN) ? ::NTV2VideoFormatToString(ref_fmt_init) : "No Signal";
        status_.reference_rate_match = ref_rate_match_init;
    }
    BC_LOG_INFO("AjaNtv2", "Initialized AJA card: " + impl_->card.GetDisplayName() +
                           " (Standard=" + ::NTV2VideoFormatToString(impl_->ntv2_format) +
                           ", Out=SDI" + std::to_string(config_.sdi_output_channel) +
                           (impl_->has_mirror_output ? ("+SDI" + std::to_string(config_.sdi_output_mirror_channel)) : "") +
                           ", In=SDI" + std::to_string(config_.sdi_input_channel) +
                           (impl_->has_secondary_input ? ("+SDI" + std::to_string(config_.sdi_input_secondary_channel)) : "") +
                           ", AudioCh=" + std::to_string(config_.format.audio_channels) + ")");
    return true;
#endif
}

bool AjaNtv2Backend::Start(OutputPullCallback on_output_pull, InputPushCallback on_input_push, std::string* error_out) {
#ifndef BROADCAST_ENABLE_AJA
    if (error_out) *error_out = "AJA NTV2 backend not compiled in";
    return false;
#else
    if (!initialized_.load(std::memory_order_acquire)) {
        if (error_out) *error_out = "AjaNtv2Backend not initialized";
        return false;
    }

    output_cb_ = std::move(on_output_pull);
    input_cb_ = std::move(on_input_push);

    // Stop any previous AutoCirculate session cleanly
    impl_->card.AutoCirculateStop(impl_->playout_channel);
    if (impl_->has_capture_channel) {
        impl_->card.AutoCirculateStop(impl_->capture_channel);
    }
    impl_->card.WaitForOutputVerticalInterrupt(impl_->playout_channel, 3);

    // Initialize AutoCirculate Output ring:
    // In shared_card_mode, use deterministic non-overlapping SDRAM frame ranges per channel (0..6, 8..14, 16..22, 24..30)
    // so two independent processes (HD on SDI1 + WAY on SDI2) NEVER collide in Corvid44 SDRAM!
    bool init_out_ok = false;
    if (config_.shared_card_mode) {
        const UWord base = static_cast<UWord>(static_cast<int>(impl_->playout_channel) * 8);
        init_out_ok = impl_->card.AutoCirculateInitForOutput(
            impl_->playout_channel, NTV2ACFrameRange(base, static_cast<UWord>(base + 6)),
            impl_->playout_audio_sys, AUTOCIRCULATE_WITH_RP188, 1);
    } else {
        init_out_ok = impl_->card.AutoCirculateInitForOutput(
            impl_->playout_channel, 7, impl_->playout_audio_sys,
            AUTOCIRCULATE_WITH_RP188, 1, 0, 0);
    }
    if (!init_out_ok) {
        if (error_out) *error_out = "AJA AutoCirculateInitForOutput failed";
        return false;
    }
    AUTOCIRCULATE_STATUS out_st;
    impl_->card.AutoCirculateGetStatus(impl_->playout_channel, out_st);
    BC_LOG_INFO("AjaNtv2", "Playout AutoCirculate SDRAM frames allocated: " +
                           std::to_string(out_st.GetStartFrame()) + ".." + std::to_string(out_st.GetEndFrame()));

    // Last-Frame-Hold on Restart (v1.6.1):
    // Do NOT overwrite AJA SDRAM frames with black here! When the service restarts, AJA's hardware
    // FrameStore is already cleanly holding the exact last on-air frame in SDRAM. Keeping SDRAM untouched
    // until PlayoutLoop pre-buffers 3 real decoded frames eliminates black/colorbar flashes completely!
    ULWord frozen_out_frame = 0;
    if (impl_->card.GetOutputFrame(impl_->playout_channel, frozen_out_frame)) {
        BC_LOG_INFO("AjaNtv2", "Last-Frame-Hold active: preserving AJA hardware output frame #" +
                               std::to_string(frozen_out_frame) + " until first real clip frame is ready.");
    }

    if (impl_->has_capture_channel) {
        bool init_in_ok = false;
        if (config_.shared_card_mode) {
            const UWord base_in = static_cast<UWord>(static_cast<int>(impl_->capture_channel) * 8);
            init_in_ok = impl_->card.AutoCirculateInitForInput(
                impl_->capture_channel, NTV2ACFrameRange(base_in, static_cast<UWord>(base_in + 6)),
                impl_->capture_audio_sys, AUTOCIRCULATE_WITH_RP188, 1);
        } else {
            init_in_ok = impl_->card.AutoCirculateInitForInput(
                impl_->capture_channel, 7, impl_->capture_audio_sys,
                AUTOCIRCULATE_WITH_RP188, 1, 0, 0);
        }
        if (init_in_ok) {
            AUTOCIRCULATE_STATUS in_st;
            impl_->card.AutoCirculateGetStatus(impl_->capture_channel, in_st);
            BC_LOG_INFO("AjaNtv2", "Capture AutoCirculate SDRAM frames allocated: " +
                                   std::to_string(in_st.GetStartFrame()) + ".." + std::to_string(in_st.GetEndFrame()));
            impl_->card.AutoCirculateStart(impl_->capture_channel);
        } else {
            BC_LOG_WARN("AjaNtv2", "AJA AutoCirculateInitForInput failed on capture channel.");
        }

#ifdef _WIN32
        if (impl_->shared_live_publisher && !impl_->live_shm) {
            SECURITY_DESCRIPTOR sd{};
            InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION);
            SetSecurityDescriptorDacl(&sd, TRUE, nullptr, FALSE);
            SECURITY_ATTRIBUTES sa{sizeof(SECURITY_ATTRIBUTES), &sd, FALSE};
            const DWORD hi = static_cast<DWORD>((sizeof(LiveSdiShmBlock) >> 32) & 0xFFFFFFFFULL);
            const DWORD lo = static_cast<DWORD>(sizeof(LiveSdiShmBlock) & 0xFFFFFFFFULL);
            impl_->live_shm_handle = CreateFileMappingA(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, hi, lo,
                                                        config_.shared_live_input_shm.c_str());
            if (impl_->live_shm_handle) {
                impl_->live_shm = static_cast<LiveSdiShmBlock*>(
                    MapViewOfFile(impl_->live_shm_handle, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(LiveSdiShmBlock)));
                if (impl_->live_shm) {
                    impl_->live_shm->magic = kLiveSdiShmMagic;
                    impl_->live_shm->version = 1;
                    impl_->live_shm->active_slot.store(0, std::memory_order_relaxed);
                    impl_->live_shm->sdi_locked.store(0, std::memory_order_relaxed);
                    impl_->live_shm->frame_seq.store(0, std::memory_order_release);
                    impl_->live_shm->width = static_cast<uint32_t>(config_.format.width);
                    impl_->live_shm->height = static_cast<uint32_t>(config_.format.height);
                    BC_LOG_INFO("AjaNtv2", "Shared Live SDI 3 publisher active: " + config_.shared_live_input_shm);
                }
            }
        }
#endif
    }

    running_.store(true, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_.running = true;
    }

    playout_thread_ = std::thread(&AjaNtv2Backend::PlayoutLoop, this);
    if (impl_->has_capture_channel) {
        capture_thread_ = std::thread(&AjaNtv2Backend::CaptureLoop, this);
    } else if (impl_->shared_live_subscriber) {
        capture_thread_ = std::thread(&AjaNtv2Backend::SharedLiveReaderLoop, this);
    }
    BC_LOG_INFO("AjaNtv2", "AJA AutoCirculate SDI Playout & Capture started.");
    return true;
#endif
}

void AjaNtv2Backend::Stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel)) return;
    if (playout_thread_.joinable()) playout_thread_.join();
    if (capture_thread_.joinable()) capture_thread_.join();

#ifdef BROADCAST_ENABLE_AJA
    if (initialized_.load(std::memory_order_acquire)) {
        impl_->card.AutoCirculateStop(impl_->playout_channel);
        if (impl_->has_capture_channel) {
            impl_->card.AutoCirculateStop(impl_->capture_channel);
        }
    }
#endif
    std::lock_guard<std::mutex> lock(status_mutex_);
    status_.running = false;
}

void AjaNtv2Backend::Shutdown() {
    Stop();
#ifdef _WIN32
    if (impl_->live_shm) {
        UnmapViewOfFile(impl_->live_shm);
        impl_->live_shm = nullptr;
    }
    if (impl_->live_shm_handle) {
        CloseHandle(impl_->live_shm_handle);
        impl_->live_shm_handle = nullptr;
    }
#endif
#ifdef BROADCAST_ENABLE_AJA
    if (initialized_.load(std::memory_order_acquire)) {
        if (config_.bypass_relay_on_shutdown && !config_.shared_card_mode) {
            SetBypassRelay(true);
        }
        impl_->card.UnsubscribeOutputVerticalEvent(impl_->playout_channel);
        if (impl_->has_capture_channel) {
            impl_->card.UnsubscribeInputVerticalEvent(impl_->capture_channel);
        }
        if (impl_->stream_acquired) {
            impl_->card.ReleaseStreamForApplication(impl_->app_signature, impl_->app_pid);
            impl_->stream_acquired = false;
        }
        impl_->card.Close();
    }
#endif
    initialized_.store(false, std::memory_order_release);
}

bool AjaNtv2Backend::SetBypassRelay(bool engage) {
#ifdef BROADCAST_ENABLE_AJA
    if (initialized_.load(std::memory_order_acquire) && impl_->has_capture_channel) {
        if (engage) {
            impl_->card.Connect(GetSDIOutputInputXpt(impl_->playout_channel, false),
                                GetSDIInputOutputXptFromChannel(impl_->capture_channel, false));
            impl_->card.EnableRP188Bypass(impl_->playout_channel);
            if (impl_->has_mirror_output) {
                impl_->card.Connect(GetSDIOutputInputXpt(impl_->playout_mirror_channel, false),
                                    GetSDIInputOutputXptFromChannel(impl_->capture_channel, false));
                impl_->card.EnableRP188Bypass(impl_->playout_mirror_channel);
            }
        } else {
            impl_->card.DisableRP188Bypass(impl_->playout_channel);
            impl_->card.Connect(GetSDIOutputInputXpt(impl_->playout_channel, false),
                                GetFrameStoreOutputXptFromChannel(impl_->playout_channel, false, false));
            if (impl_->has_mirror_output) {
                impl_->card.DisableRP188Bypass(impl_->playout_mirror_channel);
                impl_->card.Connect(GetSDIOutputInputXpt(impl_->playout_mirror_channel, false),
                                    GetFrameStoreOutputXptFromChannel(impl_->playout_channel, false, false));
            }
        }
    }
#endif
    {
        std::lock_guard<std::mutex> lock(status_mutex_);
        status_.bypass_relay_engaged = engage;
    }
    BC_LOG_WARN("AjaNtv2", std::string("Hardware SDI Bypass Routing: ") + (engage ? "ENGAGED (E-E)" : "RELEASED (PLAYOUT)"));
    return true;
}

HardwareStatus AjaNtv2Backend::GetStatus() const {
    std::lock_guard<std::mutex> lock(status_mutex_);
    return status_;
}

void AjaNtv2Backend::PlayoutLoop() {
#ifdef BROADCAST_ENABLE_AJA
#ifdef _WIN32
    DWORD mmcss_idx = 0;
    HANDLE mmcss = AvSetMmThreadCharacteristicsW(L"Pro Audio", &mmcss_idx);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
#endif
    int64_t seq = 0;
    uint64_t good_xfers = 0;
    uint64_t bad_xfers = 0;
    uint64_t genlock_unlocks = 0;
    bool prev_ref_locked = true;
    bool prev_ref_init = false;
    bool ac_started = false;
    int startup_hold_ticks = 0;
    constexpr int kMaxStartupHoldTicks = 125; // ~5.0 sec at 25fps (waits for resumed clip before starting SDI!)
    AUTOCIRCULATE_STATUS ac_status;
    AUTOCIRCULATE_TRANSFER xfer;
    const NTV2TCIndex tc_index = ::NTV2ChannelToTimecodeIndex(impl_->playout_channel, false);
    const NTV2FrameRate play_fam = ::GetFrameRateFamily(::GetNTV2FrameRateFromVideoFormat(impl_->ntv2_format));

    while (running_.load(std::memory_order_acquire)) {
        // Official AJA NTV2Player pacing: transfer whenever CanAcceptMoreOutputFrames() is true
        if (!impl_->card.AutoCirculateGetStatus(impl_->playout_channel, ac_status) ||
            !ac_status.CanAcceptMoreOutputFrames()) {
            impl_->card.WaitForOutputVerticalInterrupt(impl_->playout_channel);
            continue;
        }

        MediaFramePtr frame = output_cb_ ? output_cb_(seq++) : nullptr;
        if (!frame) continue;

        // Last-Frame-Hold gate (v1.6.1): Before AutoCirculate starts, do NOT push STANDBY/Black/ColorBar
        // frames while PlaylistEngine is still decoding frame 0 of the resumed clip! Let AJA hardware
        // keep holding the exact last on-air frame until real FileClip / LiveSdi frames arrive (max 5s).
        if (!ac_started && good_xfers == 0 && startup_hold_ticks < kMaxStartupHoldTicks) {
            const bool is_real_content =
                (frame->source == FrameSource::FileClip || frame->source == FrameSource::LiveSdi);
            if (!is_real_content) {
                startup_hold_ticks++;
                impl_->card.WaitForOutputVerticalInterrupt(impl_->playout_channel);
                continue;
            }
            if (startup_hold_ticks > 0) {
                BC_LOG_INFO("AjaNtv2", "Last-Frame-Hold released after " +
                                       std::to_string(startup_hold_ticks) +
                                       " frames — seamlessly resuming on real program video!");
            }
        }

        xfer.SetVideoBuffer(reinterpret_cast<ULWord*>(frame->video_data.data()),
                            static_cast<ULWord>(frame->video_data.size()));
        xfer.SetAudioBuffer(reinterpret_cast<ULWord*>(frame->audio_data.data()),
                            static_cast<ULWord>(frame->audio_samples * frame->format.audio_channels * sizeof(int32_t)));

        // Inject RP188 SMPTE Timecode into SDI ancillary data
        RP188_STRUCT rp188{};
        rp188.DBB = 0x00000001;
        uint32_t bcd = frame->timecode.ToRp188Bcd();
        rp188.Low = ((bcd & 0x0000000Fu)) | ((bcd & 0x000000F0u) << 4) |
                    ((bcd & 0x00000F00u) << 8) | ((bcd & 0x0000F000u) << 12);
        rp188.High = ((bcd & 0x000F0000u) >> 16) | ((bcd & 0x00F00000u) >> 12) |
                     ((bcd & 0x0F000000u) >> 8) | ((bcd & 0xF0000000u) >> 4);
        xfer.SetOutputTimeCode(NTV2_RP188(rp188), tc_index);

        bool ok = impl_->card.AutoCirculateTransfer(impl_->playout_channel, xfer);
        if (!ok && running_.load(std::memory_order_acquire)) {
            // Wait 1 VBI and retry once with the exact same frame so we never silently discard frames
            impl_->card.WaitForOutputVerticalInterrupt(impl_->playout_channel);
            ok = impl_->card.AutoCirculateTransfer(impl_->playout_channel, xfer);
        }

        if (ok) {
            good_xfers++;
            // Pre-buffer 3 frames into AJA SDRAM before starting output clock (matches AJA NTV2Player)
            if (!ac_started && good_xfers >= 3) {
                impl_->card.AutoCirculateStart(impl_->playout_channel);
                ac_started = true;
                BC_LOG_INFO("AjaNtv2", "SDI Output active (pre-buffered 3 frames, streaming to SDI" +
                                       std::to_string(config_.sdi_output_channel) + ").");
            }
        } else {
            bad_xfers++;
            if (bad_xfers <= 10 || (bad_xfers % 50) == 0) {
                impl_->card.AutoCirculateGetStatus(impl_->playout_channel, ac_status);
                BC_LOG_WARN("AjaNtv2", "AutoCirculateTransfer FAILED bad_xfers=" + std::to_string(bad_xfers) +
                                       " acState=" + std::to_string(static_cast<int>(ac_status.GetState())) +
                                       " bufLevel=" + std::to_string(ac_status.GetBufferLevel()) +
                                       " availOut=" + std::to_string(ac_status.GetNumAvailableOutputFrames()));
            }
        }

        if ((seq & 3) == 0) {
            // Detect if any external process (AJA Control Panel / AJAAgent) hijacked TaskMode!
            NTV2TaskMode cur_mode = NTV2_OEM_TASKS;
            if (impl_->card.GetTaskMode(cur_mode) && cur_mode != NTV2_OEM_TASKS) {
                ULWord owner_sig = 0;
                int32_t owner_pid = 0;
                impl_->card.GetStreamingApplication(owner_sig, owner_pid);
                BC_LOG_ERROR("AjaNtv2", "EXTERNAL APP HIJACKED AJA TASK MODE! mode=" +
                                        std::to_string(static_cast<int>(cur_mode)) +
                                        " owner_pid=" + std::to_string(owner_pid) +
                                        " — restoring NTV2_OEM_TASKS.");
                impl_->card.SetTaskMode(NTV2_OEM_TASKS);
            }

            NTV2ReferenceSource cur_ref = NTV2_REFERENCE_FREERUN;
            impl_->card.GetReference(cur_ref);
            const NTV2VideoFormat ref_fmt = impl_->card.GetReferenceVideoFormat();
            const bool ref_present = (ref_fmt != NTV2_FORMAT_UNKNOWN);
            const bool rate_match = !ref_present ||
                                    (::GetFrameRateFamily(::GetNTV2FrameRateFromVideoFormat(ref_fmt)) == play_fam);
            const bool ref_locked = (cur_ref == NTV2_REFERENCE_FREERUN)
                                        ? true
                                        : (ref_present && rate_match);
            const std::string ref_src_str = ::NTV2ReferenceSourceToString(cur_ref, true);
            const std::string ref_fmt_str = ref_present ? ::NTV2VideoFormatToString(ref_fmt) : "No Signal";

            if (prev_ref_init && prev_ref_locked && !ref_locked) {
                genlock_unlocks++;
                BC_LOG_WARN("GenlockHealth", "GENLOCK_UNLOCKED count=" + std::to_string(genlock_unlocks) +
                                             " src=" + ref_src_str + " refBnc=" + ref_fmt_str +
                                             " rateMatch=" + (rate_match ? "OK" : "MISMATCH"));
            } else if (prev_ref_init && !prev_ref_locked && ref_locked) {
                BC_LOG_INFO("GenlockHealth", "GENLOCK_RECOVERED src=" + ref_src_str + " refBnc=" + ref_fmt_str);
            }
            prev_ref_locked = ref_locked;
            prev_ref_init = true;

            if ((seq & 15) == 0) {
                std::vector<SdiPortInfo> ports;
                for (int p = 1; p <= 4; ++p) {
                    SdiPortInfo pi;
                    pi.port_number = p;
                    if (p == config_.sdi_output_channel) {
                        pi.direction = "OUT";
                        pi.role = "Program Out";
                        pi.signal_format = config_.format.StandardName();
                        pi.locked = true;
                    } else if (impl_->has_mirror_output && p == config_.sdi_output_mirror_channel) {
                        pi.direction = "OUT";
                        pi.role = "Mirror Out";
                        pi.signal_format = config_.format.StandardName();
                        pi.locked = true;
                    } else {
                        pi.direction = "IN";
                        pi.role = (p == config_.sdi_input_channel) ? "Live In" : "Secondary In";
                        NTV2VideoFormat inf = impl_->card.GetInputVideoFormat(NTV2ChannelToInputSource(static_cast<NTV2Channel>(p - 1)));
                        pi.locked = (inf != NTV2_FORMAT_UNKNOWN);
                        pi.signal_format = pi.locked ? ::NTV2VideoFormatToString(inf) : "No Signal";
                    }
                    ports.push_back(std::move(pi));
                }
                std::lock_guard<std::mutex> lock(status_mutex_);
                status_.output_frames = good_xfers;
                status_.output_dropped_frames = ac_status.acFramesDropped + bad_xfers;
                status_.output_bad_xfers = bad_xfers;
                status_.genlock_locked = ref_locked;
                status_.reference_source_active = ref_src_str;
                status_.reference_format = ref_fmt_str;
                status_.reference_rate_match = rate_match;
                status_.genlock_unlock_events = genlock_unlocks;
                status_.sdi_ports = std::move(ports);
            }
        }
    }
#ifdef _WIN32
    if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
#endif
#endif
}

void AjaNtv2Backend::CaptureLoop() {
#ifdef BROADCAST_ENABLE_AJA
#ifdef _WIN32
    DWORD mmcss_idx = 0;
    HANDLE mmcss = AvSetMmThreadCharacteristicsW(L"Pro Audio", &mmcss_idx);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
#endif
    int64_t seq = 0;
    AUTOCIRCULATE_STATUS ac_status;
    AUTOCIRCULATE_TRANSFER xfer;

    while (running_.load(std::memory_order_acquire)) {
        if (!impl_->card.AutoCirculateGetStatus(impl_->capture_channel, ac_status) ||
            ac_status.GetBufferLevel() <= 1) {
            impl_->card.WaitForInputVerticalInterrupt(impl_->capture_channel);
            continue;
        }

        auto frame = pool_->Acquire();
        xfer.SetVideoBuffer(reinterpret_cast<ULWord*>(frame->video_data.data()),
                            static_cast<ULWord>(frame->video_data.size()));
        xfer.SetAudioBuffer(reinterpret_cast<ULWord*>(frame->audio_data.data()),
                            static_cast<ULWord>(frame->audio_data.size() * sizeof(int32_t)));

        if (impl_->card.AutoCirculateTransfer(impl_->capture_channel, xfer)) {
            frame->frame_index = seq++;
            frame->source = FrameSource::LiveSdi;
            frame->source_label = "AJA SDI IN";
            frame->audio_samples = static_cast<int>(
                xfer.GetCapturedAudioByteCount() / (sizeof(int32_t) * std::max(1, frame->format.audio_channels)));
            if (frame->audio_samples <= 0 || frame->audio_samples > frame->format.samples_per_frame) {
                frame->audio_samples = frame->format.samples_per_frame;
            }
            ComputeAudioPeakDbfs(*frame);

#ifdef _WIN32
            // Publish SDI 3 Live frame into lock-free double-buffered SHM so Channel 2 (WAY) receives Live SDI 3!
            if (impl_->shared_live_publisher && impl_->live_shm) {
                const uint32_t next_slot = 1u - (impl_->live_shm->active_slot.load(std::memory_order_relaxed) & 1u);
                LiveSdiShmSlot& sl = impl_->live_shm->slots[next_slot];
                const size_t vbytes = std::min(frame->video_data.size(), kLiveSdiMaxVideoBytes);
                const size_t abytes = std::min(
                    static_cast<size_t>(frame->audio_samples) * static_cast<size_t>(frame->format.audio_channels) * sizeof(int32_t),
                    kLiveSdiMaxAudioBytes);
                if (vbytes > 0) std::memcpy(sl.video_data, frame->video_data.data(), vbytes);
                if (abytes > 0) std::memcpy(sl.audio_data, frame->audio_data.data(), abytes);
                sl.video_bytes = static_cast<uint32_t>(vbytes);
                sl.audio_samples = static_cast<uint32_t>(frame->audio_samples);
                sl.audio_channels = static_cast<uint32_t>(frame->format.audio_channels);
                sl.frame_seq = static_cast<uint64_t>(seq);
                impl_->live_shm->active_slot.store(next_slot, std::memory_order_release);
                impl_->live_shm->frame_seq.store(static_cast<uint64_t>(seq), std::memory_order_release);
            }
#endif

            if (input_cb_) input_cb_(std::move(frame));

            if ((seq & 15) == 0) {
                NTV2VideoFormat in_fmt = impl_->card.GetInputVideoFormat(NTV2ChannelToInputSource(impl_->capture_channel));
                const bool locked = (in_fmt != NTV2_FORMAT_UNKNOWN);
#ifdef _WIN32
                if (impl_->shared_live_publisher && impl_->live_shm) {
                    impl_->live_shm->sdi_locked.store(locked ? 1u : 0u, std::memory_order_release);
                }
#endif
                std::lock_guard<std::mutex> lock(status_mutex_);
                status_.input_frames = static_cast<uint64_t>(seq);
                status_.input_dropped_frames = ac_status.acFramesDropped;
                status_.sdi_input_locked = locked;
                status_.sdi_input_format = ::NTV2VideoFormatToString(in_fmt);
            }
        }
    }
#ifdef _WIN32
    if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
#endif
#endif
}

void AjaNtv2Backend::SharedLiveReaderLoop() {
#ifdef _WIN32
    uint64_t last_seq = 0;
    uint64_t local_frames = 0;
    HANDLE shm_h = nullptr;
    const LiveSdiShmBlock* shm = nullptr;

    while (running_.load(std::memory_order_acquire)) {
        if (!shm) {
            shm_h = OpenFileMappingA(FILE_MAP_READ, FALSE, config_.shared_live_input_shm.c_str());
            if (shm_h) {
                shm = static_cast<const LiveSdiShmBlock*>(
                    MapViewOfFile(shm_h, FILE_MAP_READ, 0, 0, sizeof(LiveSdiShmBlock)));
                if (shm && shm->magic == kLiveSdiShmMagic) {
                    BC_LOG_INFO("AjaNtv2", "Connected to Shared Live SDI 3 feed: " + config_.shared_live_input_shm);
                } else {
                    if (shm) { UnmapViewOfFile(shm); shm = nullptr; }
                    CloseHandle(shm_h);
                    shm_h = nullptr;
                }
            }
            if (!shm) {
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
                continue;
            }
        }

        const uint64_t cur_seq = shm->frame_seq.load(std::memory_order_acquire);
        if (cur_seq == 0 || cur_seq == last_seq) {
            std::this_thread::sleep_for(std::chrono::milliseconds(6));
            continue;
        }
        last_seq = cur_seq;

        const uint32_t slot_idx = shm->active_slot.load(std::memory_order_acquire) & 1u;
        const LiveSdiShmSlot& sl = shm->slots[slot_idx];
        if (sl.video_bytes > 0 && pool_) {
            auto frame = pool_->Acquire();
            const size_t vcopy = std::min(frame->video_data.size(), static_cast<size_t>(sl.video_bytes));
            std::memcpy(frame->video_data.data(), sl.video_data, vcopy);
            const size_t acopy = std::min(
                frame->audio_data.size() * sizeof(int32_t),
                static_cast<size_t>(sl.audio_samples) * static_cast<size_t>(std::max<uint32_t>(1u, sl.audio_channels)) * sizeof(int32_t));
            if (acopy > 0) std::memcpy(frame->audio_data.data(), sl.audio_data, acopy);
            frame->frame_index = static_cast<int64_t>(local_frames++);
            frame->source = FrameSource::LiveSdi;
            frame->source_label = "SHARED SDI3 LIVE";
            frame->audio_samples = static_cast<int>(sl.audio_samples);
            if (frame->audio_samples <= 0 || frame->audio_samples > frame->format.samples_per_frame) {
                frame->audio_samples = frame->format.samples_per_frame;
            }
            ComputeAudioPeakDbfs(*frame);
            if (input_cb_) input_cb_(std::move(frame));

            if ((local_frames & 15) == 0) {
                const bool locked = (shm->sdi_locked.load(std::memory_order_acquire) != 0u);
                std::lock_guard<std::mutex> lock(status_mutex_);
                status_.input_frames = local_frames;
                status_.sdi_input_locked = locked;
                status_.sdi_input_format = locked ? config_.format.StandardName() : "No Signal";
            }
        }
    }

    if (shm) UnmapViewOfFile(shm);
    if (shm_h) CloseHandle(shm_h);
#endif
}

} // namespace broadcast
