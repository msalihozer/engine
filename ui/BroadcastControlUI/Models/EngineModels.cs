using System.Text.Json.Serialization;

namespace BroadcastControlUI.Models;

public sealed class EngineStatusDto
{
    [JsonPropertyName("node_id")] public string NodeId { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "master";
    [JsonPropertyName("video_standard")] public string VideoStandard { get; set; } = "1080i50";
    [JsonPropertyName("clips_directory")] public string ClipsDirectory { get; set; } = "";
    [JsonPropertyName("recordings_directory")] public string RecordingsDirectory { get; set; } = "";
    [JsonPropertyName("preview_shm")] public string PreviewShm { get; set; } = "Local\\BroadcastEngine_Preview_v1";
    [JsonPropertyName("telemetry_csv_path")] public string TelemetryCsvPath { get; set; } = "";

    [JsonPropertyName("transport_state")] public string TransportState { get; set; } = "STOPPED";
    [JsonPropertyName("live_override")] public bool LiveOverride { get; set; }
    [JsonPropertyName("emergency_slate")] public bool EmergencySlate { get; set; }
    [JsonPropertyName("active_source")] public string ActiveSource { get; set; } = "BLACK";
    [JsonPropertyName("active_item_id")] public string ActiveItemId { get; set; } = "";
    [JsonPropertyName("active_item_title")] public string ActiveItemTitle { get; set; } = "";
    [JsonPropertyName("cued_item_id")] public string CuedItemId { get; set; } = "";
    [JsonPropertyName("cued_item_title")] public string CuedItemTitle { get; set; } = "";

    [JsonPropertyName("clip_current_frame")] public long ClipCurrentFrame { get; set; }
    [JsonPropertyName("clip_total_frames")] public long ClipTotalFrames { get; set; }
    [JsonPropertyName("clip_remaining_frames")] public long ClipRemainingFrames { get; set; }
    [JsonPropertyName("clip_remaining_tc")] public string ClipRemainingTc { get; set; } = "00:00:00:00";
    [JsonPropertyName("program_tc")] public string ProgramTc { get; set; } = "00:00:00:00";
    [JsonPropertyName("sdi_in_tc")] public string SdiInTc { get; set; } = "00:00:00:00";

    [JsonPropertyName("total_program_frames")] public long TotalProgramFrames { get; set; }
    [JsonPropertyName("total_capture_frames")] public long TotalCaptureFrames { get; set; }
    [JsonPropertyName("underrun_frames")] public long UnderrunFrames { get; set; }
    [JsonPropertyName("gapless_switches")] public long GaplessSwitches { get; set; }
    [JsonPropertyName("audio_shortfall_frames")] public long AudioShortfallFrames { get; set; }
    [JsonPropertyName("audio_silence_frames")] public long AudioSilenceFrames { get; set; }
    [JsonPropertyName("audio_clip_frames")] public long AudioClipFrames { get; set; }
    [JsonPropertyName("frame_pool_overflows")] public long FramePoolOverflows { get; set; }
    [JsonPropertyName("avg_decode_ms")] public double AvgDecodeMs { get; set; }
    [JsonPropertyName("max_decode_ms")] public double MaxDecodeMs { get; set; }
    [JsonPropertyName("playout_buffer_depth")] public int PlayoutBufferDepth { get; set; }
    [JsonPropertyName("playout_buffer_capacity")] public int PlayoutBufferCapacity { get; set; }
    [JsonPropertyName("capture_buffer_depth")] public int CaptureBufferDepth { get; set; }
    [JsonPropertyName("frame_pool_in_use")] public int FramePoolInUse { get; set; }
    [JsonPropertyName("frame_pool_capacity")] public int FramePoolCapacity { get; set; }

    [JsonPropertyName("program_vu_dbfs")] public double[] ProgramVuDbfs { get; set; } = new double[8];
    [JsonPropertyName("sdi_in_vu_dbfs")] public double[] SdiInVuDbfs { get; set; } = new double[8];

    [JsonPropertyName("system")] public SystemMetricsDto System { get; set; } = new();
    [JsonPropertyName("hardware")] public HardwareStatusDto Hardware { get; set; } = new();
    [JsonPropertyName("ingest")] public IngestStatusDto Ingest { get; set; } = new();
    [JsonPropertyName("graphics")] public GraphicsSummaryDto Graphics { get; set; } = new();
}

public sealed class GraphicsSummaryDto
{
    [JsonPropertyName("logo_enabled")] public bool LogoEnabled { get; set; }
    [JsonPropertyName("logo_file")] public string LogoFile { get; set; } = "";
    [JsonPropertyName("logo_loaded")] public bool LogoLoaded { get; set; }
    [JsonPropertyName("logo_loading")] public bool LogoLoading { get; set; }
    [JsonPropertyName("logo_error")] public string LogoError { get; set; } = "";
    [JsonPropertyName("clock_enabled")] public bool ClockEnabled { get; set; }
    [JsonPropertyName("html_enabled")] public bool HtmlEnabled { get; set; }
    [JsonPropertyName("html_ready")] public bool HtmlReady { get; set; }
    [JsonPropertyName("html_status")] public string HtmlStatus { get; set; } = "";
    [JsonPropertyName("banner_enabled")] public bool BannerEnabled { get; set; }
    [JsonPropertyName("banner_file")] public string BannerFile { get; set; } = "";
    [JsonPropertyName("banner_playing")] public bool BannerPlaying { get; set; }
    [JsonPropertyName("banner_frame_index")] public int BannerFrameIndex { get; set; }
    [JsonPropertyName("banner_total_frames")] public int BannerTotalFrames { get; set; }
    [JsonPropertyName("banner_error")] public string BannerError { get; set; } = "";
    [JsonPropertyName("subtitle_enabled")] public bool SubtitleEnabled { get; set; }
    [JsonPropertyName("subtitle_text")] public string SubtitleText { get; set; } = "";
    [JsonPropertyName("composite_ms")] public double CompositeMs { get; set; }
}

public sealed class LogoFileDto
{
    [JsonPropertyName("file_name")] public string FileName { get; set; } = "";
    [JsonPropertyName("full_path")] public string FullPath { get; set; } = "";
    [JsonPropertyName("size_bytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("is_animated")] public bool IsAnimated { get; set; }
    public string DisplayLabel => $"{FileName} {(IsAnimated ? "[ANIM]" : "[PNG]")}";
}

public sealed class GraphicsLogoStateDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("logo_directory")] public string LogoDirectory { get; set; } = "D:\\Logo";
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = "";
    [JsonPropertyName("offset_x")] public int OffsetX { get; set; }
    [JsonPropertyName("offset_y")] public int OffsetY { get; set; }
    [JsonPropertyName("opacity")] public double Opacity { get; set; } = 1.0;
    [JsonPropertyName("fade_ms")] public int FadeMs { get; set; } = 400;
    [JsonPropertyName("loaded")] public bool Loaded { get; set; }
    [JsonPropertyName("loading")] public bool Loading { get; set; }
    [JsonPropertyName("frame_count")] public int FrameCount { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}

public sealed class GraphicsClockStateDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("x")] public int X { get; set; } = 1660;
    [JsonPropertyName("y")] public int Y { get; set; } = 960;
    [JsonPropertyName("font_family")] public string FontFamily { get; set; } = "Segoe UI";
    [JsonPropertyName("font_size")] public int FontSize { get; set; } = 44;
    [JsonPropertyName("bold")] public bool Bold { get; set; } = true;
    [JsonPropertyName("format")] public string Format { get; set; } = "HH:mm:ss";
    [JsonPropertyName("text_color")] public string TextColor { get; set; } = "#FFFFFF";
    [JsonPropertyName("box_enabled")] public bool BoxEnabled { get; set; } = true;
    [JsonPropertyName("box_color")] public string BoxColor { get; set; } = "#0F172A";
    [JsonPropertyName("box_opacity")] public double BoxOpacity { get; set; } = 0.78;
    [JsonPropertyName("shadow_enabled")] public bool ShadowEnabled { get; set; } = true;
    [JsonPropertyName("opacity")] public double Opacity { get; set; } = 1.0;
    [JsonPropertyName("fade_ms")] public int FadeMs { get; set; } = 300;
}

public sealed class GraphicsHtmlStateDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("offset_x")] public int OffsetX { get; set; }
    [JsonPropertyName("offset_y")] public int OffsetY { get; set; }
    [JsonPropertyName("opacity")] public double Opacity { get; set; } = 1.0;
    [JsonPropertyName("fade_ms")] public int FadeMs { get; set; } = 400;
    [JsonPropertyName("renderer_running")] public bool RendererRunning { get; set; }
    [JsonPropertyName("ready")] public bool Ready { get; set; }
    [JsonPropertyName("frame_seq")] public long FrameSeq { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
}

public sealed class GraphicsBannerStateDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("banner_directory")] public string BannerDirectory { get; set; } = "D:\\Logo\\banners";
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = "";
    [JsonPropertyName("loop")] public bool Loop { get; set; }
    [JsonPropertyName("offset_x")] public int OffsetX { get; set; }
    [JsonPropertyName("offset_y")] public int OffsetY { get; set; }
    [JsonPropertyName("opacity")] public double Opacity { get; set; } = 1.0;
    [JsonPropertyName("fade_ms")] public int FadeMs { get; set; } = 300;
    [JsonPropertyName("playing")] public bool Playing { get; set; }
    [JsonPropertyName("frame_index")] public int FrameIndex { get; set; }
    [JsonPropertyName("total_frames")] public int TotalFrames { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}

public sealed class GraphicsSubtitleStateDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("scroll_enabled")] public bool ScrollEnabled { get; set; } = true;
    [JsonPropertyName("scroll_speed")] public int ScrollSpeed { get; set; } = 140;
    [JsonPropertyName("y")] public int Y { get; set; } = 985;
    [JsonPropertyName("bar_height")] public int BarHeight { get; set; } = 68;
    [JsonPropertyName("bg_color")] public string BgColor { get; set; } = "#FFFFFF";
    [JsonPropertyName("bg_opacity")] public double BgOpacity { get; set; } = 0.95;
    [JsonPropertyName("text_color")] public string TextColor { get; set; } = "#0F172A";
    [JsonPropertyName("font_family")] public string FontFamily { get; set; } = "Segoe UI";
    [JsonPropertyName("font_size")] public int FontSize { get; set; } = 36;
    [JsonPropertyName("bold")] public bool Bold { get; set; } = true;
    [JsonPropertyName("opacity")] public double Opacity { get; set; } = 1.0;
    [JsonPropertyName("fade_ms")] public int FadeMs { get; set; } = 300;
}

public sealed class GraphicsFullStateDto
{
    [JsonPropertyName("logo")] public GraphicsLogoStateDto Logo { get; set; } = new();
    [JsonPropertyName("banner")] public GraphicsBannerStateDto Banner { get; set; } = new();
    [JsonPropertyName("subtitle")] public GraphicsSubtitleStateDto Subtitle { get; set; } = new();
    [JsonPropertyName("clock")] public GraphicsClockStateDto Clock { get; set; } = new();
    [JsonPropertyName("html")] public GraphicsHtmlStateDto Html { get; set; } = new();
    [JsonPropertyName("last_composite_ms")] public double LastCompositeMs { get; set; }
}

public sealed class SystemMetricsDto
{
    [JsonPropertyName("process_cpu_percent")] public double ProcessCpuPercent { get; set; }
    [JsonPropertyName("system_cpu_percent")] public double SystemCpuPercent { get; set; }
    [JsonPropertyName("process_ram_mb")] public double ProcessRamMb { get; set; }
    [JsonPropertyName("process_private_mb")] public double ProcessPrivateMb { get; set; }
    [JsonPropertyName("system_ram_used_mb")] public double SystemRamUsedMb { get; set; }
    [JsonPropertyName("system_ram_total_mb")] public double SystemRamTotalMb { get; set; }
    [JsonPropertyName("uptime_seconds")] public long UptimeSeconds { get; set; }
}

public sealed class SdiPortInfoDto
{
    [JsonPropertyName("port_number")] public int PortNumber { get; set; }
    [JsonPropertyName("direction")] public string Direction { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("signal_format")] public string SignalFormat { get; set; } = "";
    [JsonPropertyName("locked")] public bool Locked { get; set; }
    public string Summary => $"SDI {PortNumber} [{Direction}] {Role} — {SignalFormat}";
}

public sealed class DetectedDeviceDto
{
    [JsonPropertyName("backend")] public string Backend { get; set; } = "";
    [JsonPropertyName("device_index")] public int DeviceIndex { get; set; }
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("serial_number")] public string SerialNumber { get; set; } = "";
    [JsonPropertyName("num_sdi_ports")] public int NumSdiPorts { get; set; }
    [JsonPropertyName("bidirectional_sdi")] public bool BidirectionalSdi { get; set; }
    [JsonPropertyName("ports")] public List<SdiPortInfoDto> Ports { get; set; } = new();
    public string Label => $"[{Backend.ToUpperInvariant()} #{DeviceIndex}] {DisplayName} ({NumSdiPorts} SDI, SN:{SerialNumber})";
}

public sealed class HardwareConfigDto
{
    [JsonPropertyName("backend")] public string Backend { get; set; } = "aja";
    [JsonPropertyName("device_index")] public int DeviceIndex { get; set; }
    [JsonPropertyName("video_standard")] public string VideoStandard { get; set; } = "1080i50";
    [JsonPropertyName("audio_channels")] public int AudioChannels { get; set; } = 8;
    [JsonPropertyName("sdi_output_channel")] public int SdiOutputChannel { get; set; } = 1;
    [JsonPropertyName("sdi_output_mirror_channel")] public int SdiOutputMirrorChannel { get; set; } = 2;
    [JsonPropertyName("sdi_input_channel")] public int SdiInputChannel { get; set; } = 3;
    [JsonPropertyName("sdi_input_secondary_channel")] public int SdiInputSecondaryChannel { get; set; } = 4;
    [JsonPropertyName("reference_source")] public string ReferenceSource { get; set; } = "external";
    [JsonPropertyName("clips_directory")] public string ClipsDirectory { get; set; } = "D:\\Clips";
    [JsonPropertyName("recordings_directory")] public string RecordingsDirectory { get; set; } = "D:\\Recordings";
}

public sealed class HardwareStatusDto
{
    [JsonPropertyName("backend_name")] public string BackendName { get; set; } = "";
    [JsonPropertyName("device_name")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("running")] public bool Running { get; set; }
    [JsonPropertyName("genlock_locked")] public bool GenlockLocked { get; set; }
    [JsonPropertyName("reference_source_active")] public string ReferenceSourceActive { get; set; } = "";
    [JsonPropertyName("reference_format")] public string ReferenceFormat { get; set; } = "";
    [JsonPropertyName("reference_rate_match")] public bool ReferenceRateMatch { get; set; } = true;
    [JsonPropertyName("genlock_unlock_events")] public long GenlockUnlockEvents { get; set; }
    [JsonPropertyName("sdi_input_locked")] public bool SdiInputLocked { get; set; }
    [JsonPropertyName("sdi_input_format")] public string SdiInputFormat { get; set; } = "";
    [JsonPropertyName("bypass_relay_engaged")] public bool BypassRelayEngaged { get; set; }
    [JsonPropertyName("output_frames")] public long OutputFrames { get; set; }
    [JsonPropertyName("output_dropped_frames")] public long OutputDroppedFrames { get; set; }
    [JsonPropertyName("output_bad_xfers")] public long OutputBadXfers { get; set; }
    [JsonPropertyName("input_frames")] public long InputFrames { get; set; }
    [JsonPropertyName("avg_frame_jitter_ms")] public double AvgFrameJitterMs { get; set; }
    [JsonPropertyName("max_frame_jitter_ms")] public double MaxFrameJitterMs { get; set; }
    [JsonPropertyName("temperature_c")] public double TemperatureC { get; set; }
    [JsonPropertyName("sdi_ports")] public List<SdiPortInfoDto> SdiPorts { get; set; } = new();
}

public sealed class IngestStatusDto
{
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("source_name")] public string SourceName { get; set; } = "";
    [JsonPropertyName("current_file")] public string CurrentFile { get; set; } = "";
    [JsonPropertyName("frames_written")] public long FramesWritten { get; set; }
    [JsonPropertyName("frames_dropped")] public long FramesDropped { get; set; }
    [JsonPropertyName("segments_completed")] public int SegmentsCompleted { get; set; }
    [JsonPropertyName("queue_depth")] public int QueueDepth { get; set; }
    [JsonPropertyName("duration_tc")] public string DurationTc { get; set; } = "00:00:00:00";
}

public sealed class ClipMetadataDto
{
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = "";
    [JsonPropertyName("file_name")] public string FileName { get; set; } = "";
    [JsonPropertyName("file_size_bytes")] public long FileSizeBytes { get; set; }
    [JsonPropertyName("video_codec")] public string VideoCodec { get; set; } = "";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("total_audio_channels")] public int TotalAudioChannels { get; set; }
    [JsonPropertyName("audio_sample_rate")] public int AudioSampleRate { get; set; }
    [JsonPropertyName("duration_frames")] public long DurationFrames { get; set; }
    [JsonPropertyName("duration_tc")] public string DurationTc { get; set; } = "00:00:00:00";
    [JsonPropertyName("start_tc")] public string StartTc { get; set; } = "00:00:00:00";
    [JsonPropertyName("broadcast_compliant")] public bool BroadcastCompliant { get; set; }
    [JsonPropertyName("compliance_note")] public string ComplianceNote { get; set; } = "";
    [JsonPropertyName("valid")] public bool Valid { get; set; }

    public string FormatSummary => $"{Width}x{Height} {VideoCodec} | {TotalAudioChannels}ch {AudioSampleRate / 1000}kHz";
    public string SizeMb => $"{FileSizeBytes / (1024.0 * 1024.0):F1} MB";
}

public sealed class MamCategoryDto
{
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
}

public sealed class MamMediaItemDto
{
    public int FileId { get; set; }
    public string Name { get; set; } = "";
    public string FileName { get; set; } = "";
    public long DurationMs { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string Codec { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public string CategoryName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public bool OnPlayoutServer { get; set; }
    public string PlayoutUncPath { get; set; } = "";
    public string HighResPath { get; set; } = "";

    public long DurationFrames => DurationMs > 0 ? DurationMs / 40L : 0L;

    public string DurationDotTc
    {
        get
        {
            long f = DurationFrames;
            long ff = f % 25;
            long sec = f / 25;
            return $"{sec / 3600:D2}:{(sec % 3600) / 60:D2}:{sec % 60:D2}.{ff:D2}";
        }
    }

    public string ServerStatus => OnPlayoutServer ? "● HAZIR (SemTV)" : "○ Sadece MAM";
    public string ServerStatusBrush => PlaylistItemDto.IsLightTheme
        ? (OnPlayoutServer ? "#15803D" : "#B45309")
        : (OnPlayoutServer ? "#4CAF50" : "#FFB74D");
    public string SizeMb => $"{FileSizeBytes / (1024.0 * 1024.0):F0} MB";
    public string FileIdText => FileId.ToString();
}

public sealed class MamLocationEntryDto
{
    public int StorageId { get; set; }
    public string RawPath { get; set; } = "";
    public string NormalizedPath { get; set; } = "";
    public bool IsMain { get; set; }
    public string LocationLabel { get; set; } = "";
}

public sealed class MamClipDetailsDto
{
    public int FileId { get; set; }
    public string Name { get; set; } = "";
    public string FileName { get; set; } = "";
    public long DurationMs { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string Codec { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public string CategoryName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public List<MamLocationEntryDto> Locations { get; set; } = new();

    public string SizeText => FileSizeBytes >= 1024L * 1024L * 1024L
        ? $"{FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
        : (FileSizeBytes > 0 ? $"{FileSizeBytes / (1024.0 * 1024.0):F1} MB" : "--");

    public string FormatSummary => (Width > 0 && Height > 0)
        ? $"{Width}x{Height} {Codec}".Trim()
        : (string.IsNullOrWhiteSpace(Codec) ? "--" : Codec);
}

public sealed class ArchiveMediaItemDto
{
    public string FileName { get; set; } = "";
    public string RelativeFolder { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public DateTime LastModified { get; set; }

    public string SizeMb => FileSizeBytes >= 1024L * 1024L * 1024L
        ? $"{FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
        : $"{FileSizeBytes / (1024.0 * 1024.0):F0} MB";

    public string DisplayDate => LastModified == DateTime.MinValue ? "" : LastModified.ToString("dd.MM.yyyy");
}

public sealed class ScheduledBannerDto
{
    public string ProgramName { get; set; } = "";
    public string BannerName { get; set; } = "";
    public string ScheduleTime { get; set; } = "";
    public string Status { get; set; } = "Bekliyor";
}

public sealed class PlaylistItemDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "CLIP";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = "";
    [JsonPropertyName("in_frame")] public long InFrame { get; set; }
    [JsonPropertyName("out_frame")] public long OutFrame { get; set; }
    [JsonPropertyName("duration_frames")] public long DurationFrames { get; set; }
    [JsonPropertyName("duration_tc")] public string DurationTc { get; set; } = "00:00:00:00";
    [JsonPropertyName("loop")] public bool Loop { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "READY";
    [JsonPropertyName("error_message")] public string ErrorMessage { get; set; } = "";
    [JsonPropertyName("logo_file")] public string LogoFile { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("file_missing")] public bool FileMissing { get; set; }
    [JsonPropertyName("warning_text")] public string WarningText { get; set; } = "";

    // Computed display fields for Cinegy-style Rundown Grid
    [JsonIgnore] public int RowNumber { get; set; }
    [JsonIgnore] public string StartTimeText { get; set; } = "";

    [JsonIgnore]
    public string NameText => !string.IsNullOrWhiteSpace(Title)
        ? Title
        : (Type == "LIVE" ? "CANLI YAYIN (SDI)" : System.IO.Path.GetFileNameWithoutExtension(FilePath));

    [JsonIgnore]
    public string FileIdText => Type == "LIVE"
        ? "LIVE-SDI"
        : (string.IsNullOrWhiteSpace(FilePath) ? Id : System.IO.Path.GetFileNameWithoutExtension(FilePath));

    [JsonIgnore]
    public bool HasTrim => InFrame > 0 || (OutFrame > 0 && DurationFrames > 0 && OutFrame < DurationFrames);

    [JsonIgnore]
    public string TrimInText => InFrame > 0 ? FormatFramesDot(InFrame) : "";

    [JsonIgnore]
    public string TrimOutText => (OutFrame > 0 && (InFrame > 0 || (DurationFrames > 0 && OutFrame < DurationFrames)))
        ? FormatFramesDot(OutFrame)
        : "";

    private static string FormatFramesDot(long frames)
    {
        long f = Math.Max(0, frames);
        long ff = f % 25;
        long sec = f / 25;
        return $"{sec / 3600:D2}:{(sec % 3600) / 60:D2}:{sec % 60:D2}.{ff:D2}";
    }

    [JsonIgnore]
    public string DurationDotTc => (Type == "LIVE" && DurationFrames <= 0) ? "∞ LIVE" : FormatFramesDot(DurationFrames);

    [JsonIgnore]
    public bool IsCommercialBreak
    {
        get
        {
            string cat = (Category ?? "").ToLowerInvariant();
            string t = (Title ?? "").ToLowerInvariant();
            return cat.Contains("reklam") || t.StartsWith("reklam") || t.StartsWith("r_");
        }
    }

    [JsonIgnore]
    public bool IsCommercialItem
    {
        get
        {
            string cat = (Category ?? "").ToLowerInvariant();
            string title = (Title ?? "").ToLowerInvariant();
            string fn = System.IO.Path.GetFileName(FilePath ?? "").ToLowerInvariant();
            return cat.Contains("reklam") || title.StartsWith("r_") || title.StartsWith("reklam") ||
                   fn.StartsWith("r_") || fn.StartsWith("reklam");
        }
    }

    [JsonIgnore]
    public string EffectiveWarningText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(WarningText)) return "";
            // 1440x1080 (HDV/XDCAM EX 16:9) is valid everywhere; also suppress resolution warnings for commercials (Reklam)
            var parts = WarningText.Split(new[] { ';', '|', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>();
            foreach (var rawPart in parts)
            {
                string p = rawPart.Trim();
                if (string.IsNullOrEmpty(p)) continue;
                string low = p.ToLowerInvariant();
                if (low.Contains("1440x1080") || low.Contains("1440*1080")) continue;
                bool isResWarn = low.Contains("1920x1080") || low.Contains("resolution") ||
                                 low.Contains("çözünürlük") || low.Contains("cozunurluk") ||
                                 low.Contains("non-1080") || low.Contains("expected 1920");
                if (IsCommercialItem && isResWarn) continue;
                kept.Add(p);
            }
            return string.Join("; ", kept);
        }
    }

    [JsonIgnore]
    public bool HasWarning => !string.IsNullOrWhiteSpace(EffectiveWarningText) || (Type == "CLIP" && !FileMissing && DurationFrames <= 0);

    [JsonIgnore]
    public bool IsLiveRow
    {
        get
        {
            if (string.Equals(Type, "LIVE", StringComparison.OrdinalIgnoreCase)) return true;
            string cat = (Category ?? "").ToLowerInvariant();
            string logo = (LogoFile ?? "").ToLowerInvariant();
            return cat.Contains("canlı") || cat.Contains("canli") || cat == "live" ||
                   logo.Contains("_canli") || logo.Contains("canli.");
        }
    }

    [JsonIgnore]
    public string StatusColumnText
    {
        get
        {
            if (FileMissing || State == "ERROR") return "✖";
            if (HasWarning) return "⚠";
            if (IsLiveRow) return "● LIVE";
            if (Loop) return "↻";
            return "";
        }
    }

    [JsonIgnore]
    public string StatusBadgeBg
    {
        get
        {
            if (FileMissing || State == "ERROR") return "#DC2626";
            if (HasWarning) return "#D97706";
            if (IsLiveRow) return "#DC2626";
            if (Loop) return "#0284C7";
            return "Transparent";
        }
    }

    [JsonIgnore]
    public string StatusBadgeBorder
    {
        get
        {
            if (FileMissing || State == "ERROR") return "#F87171";
            if (HasWarning) return "#FBBF24";
            if (IsLiveRow) return "#FCA5A5";
            if (Loop) return "#38BDF8";
            return "Transparent";
        }
    }

    [JsonIgnore]
    public string StatusBadgeFg
    {
        get
        {
            if (FileMissing || State == "ERROR" || HasWarning || IsLiveRow || Loop) return "#FFFFFF";
            return "Transparent";
        }
    }

    [JsonIgnore]
    public string P1Symbol
    {
        get
        {
            if (State == "ON_AIR") return "▶";
            if (State == "CUED") return "▼";
            if (FileMissing || State == "ERROR") return "●";
            if (HasWarning) return "▲";
            return "●";
        }
    }

    [JsonIgnore]
    public string P1Brush
    {
        get
        {
            if (State == "ON_AIR") return "#5EEAD4";
            if (State == "CUED") return "#FEF08A";
            if (State == "ERROR") return "#FF3B30";
            if (FileMissing) return "#F43F5E";
            if (HasWarning) return "#FACC15";
            if (State == "DONE") return "#64748B";
            if (IsLiveRow) return "#1B4375";
            return "#007A87";
        }
    }

    [JsonIgnore]
    public string P1BoxBorder => State == "ON_AIR" ? "#5EEAD4" : (State == "CUED" ? "#FDE68A" : (IsLiveRow ? "#3B82F6" : "Transparent"));

    [JsonIgnore]
    public string P1BoxBg => State == "ON_AIR" ? "#004D56" : (State == "CUED" ? "#664A12" : (IsLiveRow ? (IsLightTheme ? "#C7D8EE" : "#15294A") : "Transparent"));

    [JsonIgnore]
    public string SeeText
    {
        get
        {
            if (State == "ON_AIR") return IsLiveRow ? "CANLI YAYINDA" : "YAYINDA";
            if (State == "CUED") return IsLiveRow ? "CANLI SIRADA" : "SIRADAKİ";
            if (State == "ERROR") return "HATA";
            if (FileMissing) return "BULUNAMADI";
            if (State == "DONE") return "BİTTİ";
            if (IsLiveRow) return "CANLI";
            if (HasWarning) return "UYARI";
            return "HAZIR";
        }
    }

    [JsonIgnore]
    public string EventFlagText => !string.IsNullOrWhiteSpace(LogoFile) ? "LOGO" : "";

    [JsonIgnore]
    public string LogoDisplay => string.IsNullOrWhiteSpace(LogoFile) ? "" : System.IO.Path.GetFileNameWithoutExtension(LogoFile);

    public static bool IsLightTheme { get; set; }

    [JsonIgnore]
    public string RowBgBrush
    {
        get
        {
            // Semerkand TV Kurumsal Renkleri:
            // - Yayında (ON-AIR): Semerkand Turkuazı (#007A87)
            // - Kafaya Alınan / Sıradaki (CUED): Semerkand Kurumsal Altın (#A87C28)
            // - Canlı (LIVE): Kurumsal Lacivert Tonu
            // - Hata / Bulunmayan: Kırmızı / Bordo
            if (State == "ON_AIR") return "#007A87";
            if (State == "CUED") return "#A87C28";
            if (State == "ERROR") return "#991B1B";
            if (FileMissing) return "#7F1D48";
            if (IsLiveRow) return IsLightTheme ? "#CCD9EB" : "#1B2D4A";

            // Normal satırlar (HAZIR, BİTTİ): Açık Antrasit (Light) / Koyu Antrasit (Dark)
            if (IsLightTheme)
                return (RowNumber % 2 == 0) ? "#DCE1E8" : "#E6EAEF";
            return (RowNumber % 2 == 0) ? "#191F2C" : "#141923";
        }
    }

    [JsonIgnore]
    public string RowFgBrush
    {
        get
        {
            if (State == "ON_AIR") return "#FFFFFF";
            if (State == "CUED") return "#FFFDF5";
            if (State == "ERROR") return "#FEE2E2";
            if (FileMissing) return "#FCE7F3";
            if (IsLiveRow) return IsLightTheme ? "#122B4A" : "#DBEAFE";
            if (State == "DONE") return IsLightTheme ? "#64748B" : "#64748B";
            return IsLightTheme ? "#18202B" : "#E2E8F0";
        }
    }

    [JsonIgnore]
    public bool IsHighlightedRow => State == "ON_AIR" || State == "CUED" || State == "ERROR" || FileMissing;

    [JsonIgnore]
    public string LogoFgBrush
    {
        get
        {
            if (IsHighlightedRow) return "#FEF08A";
            if (IsLiveRow) return IsLightTheme ? "#9A3412" : "#FDE047";
            return IsLightTheme ? "#8C6214" : "#FCD34D";
        }
    }

    [JsonIgnore]
    public string TrimFgBrush
    {
        get
        {
            if (IsHighlightedRow) return "#E0F2FE";
            return IsLightTheme ? "#006470" : "#38BDF8";
        }
    }
}

public sealed class LogEntryDto
{
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = "";
    [JsonPropertyName("level")] public string Level { get; set; } = "INFO";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("component")] public string Component { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";

    public string ResolvedCategory
    {
        get
        {
            if (!string.IsNullOrEmpty(Category)) return Category.ToUpperInvariant();
            return Component switch
            {
                "PlaylistEngine" or "ClipAudit" or "Graphics" or "MxfReader" or "DecoderSlot" => "PLAYOUT",
                "VideoHealth" or "HardwareHealth" => "VIDEO",
                "AudioHealth" => "AUDIO",
                "AjaNtv2" or "GenlockHealth" or "DeckLink" or "VirtualSDI" or "BackendFactory" => "HARDWARE",
                "Controller" or "Connection" or "Operator" or "AudioMonitor" => "CONTROLLER",
                _ => "SYSTEM"
            };
        }
    }

    public string ShortTime
    {
        get
        {
            if (Timestamp.Length >= 19) return Timestamp.Substring(11, 8);
            return Timestamp;
        }
    }

    public string GroupLabel => ResolvedCategory switch
    {
        "PLAYOUT" => "YAYIN",
        "VIDEO" => "VİDEO",
        "AUDIO" => "SES",
        "HARDWARE" => "DONANIM",
        "CONTROLLER" => "CONTROLLER",
        _ => "SİSTEM"
    };

    public bool IsAlarm => Level is "WARN" or "ERROR" or "FATAL";

    public string LevelBrush => PlaylistItemDto.IsLightTheme
        ? Level switch
        {
            "ERROR" or "FATAL" => "#B91C1C",
            "WARN" => "#B45309",
            _ => "#0369A1"
        }
        : Level switch
        {
            "ERROR" or "FATAL" => "#FF6B6B",
            "WARN" => "#FFD54F",
            _ => "#81D4FA"
        };

    public string GroupBrush => ResolvedCategory switch
    {
        "PLAYOUT" => PlaylistItemDto.IsLightTheme ? "#15803D" : "#81C784",
        "VIDEO" => PlaylistItemDto.IsLightTheme ? "#7E22CE" : "#CE93D8",
        "AUDIO" => PlaylistItemDto.IsLightTheme ? "#0E7490" : "#4DD0E1",
        "HARDWARE" => PlaylistItemDto.IsLightTheme ? "#1D4ED8" : "#64B5F6",
        "CONTROLLER" => PlaylistItemDto.IsLightTheme ? "#B45309" : "#FFB74D",
        _ => PlaylistItemDto.IsLightTheme ? "#475569" : "#B0BEC5"
    };

    public string RowBgBrush => PlaylistItemDto.IsLightTheme
        ? Level switch
        {
            "ERROR" or "FATAL" => "#FEE2E2",
            "WARN" => "#FEF3C7",
            _ => "Transparent"
        }
        : Level switch
        {
            "ERROR" or "FATAL" => "#2C1518",
            "WARN" => "#2B2414",
            _ => "Transparent"
        };
}
