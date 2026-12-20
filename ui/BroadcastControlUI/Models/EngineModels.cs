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

    [JsonPropertyName("black_alarm_active")] public bool BlackAlarmActive { get; set; }
    [JsonPropertyName("black_screen_sec")] public double BlackScreenSec { get; set; }
    [JsonPropertyName("freeze_alarm_active")] public bool FreezeAlarmActive { get; set; }
    [JsonPropertyName("freeze_frame_sec")] public double FreezeFrameSec { get; set; }
    [JsonPropertyName("decode_stall_alarm_active")] public bool DecodeStallAlarmActive { get; set; }
    [JsonPropertyName("decode_stall_sec")] public double DecodeStallSec { get; set; }
    [JsonPropertyName("silence_alarm_active")] public bool SilenceAlarmActive { get; set; }
    [JsonPropertyName("audio_silence_sec")] public double AudioSilenceSec { get; set; }
    [JsonPropertyName("failsafe_loop_active")] public bool FailsafeLoopActive { get; set; }
    [JsonPropertyName("failsafe_clip_path")] public string FailsafeClipPath { get; set; } = "";
    [JsonPropertyName("auto_skip_count")] public long AutoSkipCount { get; set; }
    [JsonPropertyName("active_alarm_code")] public string ActiveAlarmCode { get; set; } = "";
    [JsonPropertyName("active_alarm_message")] public string ActiveAlarmMessage { get; set; } = "";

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
    [JsonPropertyName("clips_disk_free_gb")] public double ClipsDiskFreeGb { get; set; }
    [JsonPropertyName("clips_disk_free_bytes")] public long ClipsDiskFreeBytes { get; set; }
    [JsonPropertyName("clips_disk_total_bytes")] public long ClipsDiskTotalBytes { get; set; }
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

public sealed class PlaylistItemDto : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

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
    private int _rowNumber;
    [JsonIgnore]
    public int RowNumber
    {
        get => _rowNumber;
        set { if (_rowNumber != value) { _rowNumber = value; PropertyChanged?.Invoke(this, new(nameof(RowNumber))); } }
    }

    private string _startTimeText = "";
    [JsonIgnore]
    public string StartTimeText
    {
        get => _startTimeText;
        set { if (_startTimeText != value) { _startTimeText = value; PropertyChanged?.Invoke(this, new(nameof(StartTimeText))); } }
    }

    [JsonIgnore] public bool IsMarked { get; set; }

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
            string cat = (Category ?? "").Trim().ToLowerInvariant();
            string t = (Title ?? "").Trim().ToLowerInvariant();
            return cat.Contains("reklam") || t.StartsWith("reklam") || t.StartsWith("r_");
        }
    }

    [JsonIgnore]
    public bool IsProgramItem
    {
        get
        {
            if (Type == "LIVE") return true;
            if (IsCommercialBreak) return false;

            string cat = (Category ?? "").Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(cat))
            {
                if (cat.Contains("reklam") || cat.Contains("dolgu") ||
                    cat.Contains("jenerik") || cat.Contains("intro") || cat.Contains("i̇ntro") ||
                    cat.Contains("tanıtım") || cat.Contains("tanitim") ||
                    cat.Contains("fragman") || cat.Contains("spot"))
                {
                    return false;
                }
                return true; // Dini, Kültürel, Çocuk, Haber, Belgesel, Program, vb.
            }

            string t = (Title ?? "").Trim().ToLowerInvariant();
            if (t.Contains("intro") || t.Contains("jenerik") || t.Contains("tanitim") || t.Contains("fragman"))
                return false;
            return DurationFrames >= 25L * 180L; // Kategorisiz 3+ dk içerikler program sayılır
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
            string prefix = IsMarked ? "🔖 " : "";
            if (FileMissing || State == "ERROR") return prefix + "✖";
            if (HasWarning) return prefix + "⚠";
            if (IsLiveRow) return prefix + "● LIVE";
            if (IsMarked) return "🔖 MARK";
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
            if (IsMarked) return "#D97706";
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
            if (IsMarked) return "#FDE68A";
            if (Loop) return "#38BDF8";
            return "Transparent";
        }
    }

    [JsonIgnore]
    public string StatusBadgeFg
    {
        get
        {
            if (FileMissing || State == "ERROR" || HasWarning || IsLiveRow || IsMarked || Loop) return "#FFFFFF";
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
            if (HasWarning && !FileMissing && State != "ERROR") return "▲";
            return "";
        }
    }

    [JsonIgnore]
    public System.Windows.Visibility P1DotVisibility =>
        string.IsNullOrEmpty(P1Symbol) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    [JsonIgnore]
    public System.Windows.Visibility P1SymbolVisibility =>
        string.IsNullOrEmpty(P1Symbol) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    [JsonIgnore]
    public string P1DotFill
    {
        get
        {
            if (State == "ERROR" || FileMissing) return "#EF4444";
            if (IsLiveRow) return "#EF4444";
            if (State == "DONE") return "#64748B";
            // HAZIR (Ready): büyük canlı yayın yeşili
            return IsLightTheme ? "#16A34A" : "#22C55E";
        }
    }

    [JsonIgnore]
    public string P1DotStroke
    {
        get
        {
            if (State == "ERROR" || FileMissing || IsLiveRow) return "#991B1B";
            if (State == "DONE") return "#475569";
            return IsLightTheme ? "#14532D" : "#86EFAC";
        }
    }

    [JsonIgnore]
    public string P1Brush
    {
        get
        {
            if (State == "ON_AIR") return "#FFFFFF";
            if (State == "CUED") return IsLightTheme ? "#14532D" : "#86EFAC";
            if (HasWarning) return "#F59E0B";
            return "#22C55E";
        }
    }

    [JsonIgnore]
    public string P1BoxBorder => State == "ON_AIR" ? "#4ADE80" : (State == "CUED" ? "#4ADE80" : (IsLiveRow ? "#EF4444" : "Transparent"));

    [JsonIgnore]
    public string P1BoxBg => State == "ON_AIR" ? "#16A34A" : (State == "CUED" ? (IsLightTheme ? "#A7D9B7" : "#1B4332") : (IsLiveRow ? (IsLightTheme ? "#F4B8C0" : "#5C1922") : "Transparent"));

    [JsonIgnore]
    public string SeeText
    {
        get
        {
            if (State == "ON_AIR") return IsLiveRow ? "● Canlı Yayında" : "▶ Yayında";
            if (State == "CUED") return IsLiveRow ? "⏭ Canlı Sıradaki" : "⏭ Sıradaki";
            if (State == "ERROR") return "⚠ Hata";
            if (FileMissing) return "⚠ Eksik";
            if (State == "DONE") return "✓ Bitti";
            if (IsLiveRow) return "● Canlı";
            if (HasWarning) return "⚠ Uyarı";
            return "○ Bekliyor";
        }
    }

    [JsonIgnore]
    public string SeeBadgeBg
    {
        get
        {
            if (State == "ON_AIR") return IsLiveRow ? "#DC2626" : "#16A34A";
            if (State == "CUED") return IsLightTheme ? "#B45309" : "#78480F";
            if (State == "ERROR" || FileMissing || IsLiveRow) return "#991B1B";
            if (HasWarning) return "#92400E";
            if (State == "DONE") return IsLightTheme ? "#CBD5E1" : "#1E2736";
            return IsLightTheme ? "#CBD5E1" : "#1B2536";
        }
    }

    [JsonIgnore]
    public string SeeBadgeBorder
    {
        get
        {
            if (State == "ON_AIR") return IsLiveRow ? "#F87171" : "#4ADE80";
            if (State == "CUED") return "#F59E0B";
            if (State == "ERROR" || FileMissing || IsLiveRow) return "#EF4444";
            if (HasWarning) return "#F59E0B";
            return IsLightTheme ? "#94A3B8" : "#2D3B52";
        }
    }

    [JsonIgnore]
    public string SeeBadgeFg
    {
        get
        {
            if (State == "ON_AIR" || State == "ERROR" || FileMissing || IsLiveRow || HasWarning) return "#FFFFFF";
            if (State == "CUED") return "#FEF3C7";
            if (State == "DONE") return IsLightTheme ? "#475569" : "#94A3B8";
            return IsLightTheme ? "#334155" : "#CBD5E1";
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
            // Midnight Broadcast Executive Theme (Matching Mockup: Emerald ON-AIR, Warm Amber CUED, Slate Rows)
            if (State == "ON_AIR") return IsLightTheme ? "#15803D" : "#103527";
            if (State == "CUED") return IsLightTheme ? "#FEF3C7" : "#1C212A";
            if (State == "ERROR") return IsLightTheme ? "#F5B7BC" : "#4A141E";
            if (FileMissing) return IsLightTheme ? "#F3C6CB" : "#3A131C";
            if (IsLiveRow) return IsLightTheme ? "#F8C8CE" : "#3B131C";

            if (IsLightTheme)
                return (RowNumber % 2 == 0) ? "#D8DDE5" : "#E2E6EC";
            return (RowNumber % 2 == 0) ? "#111A2A" : "#0E1624";
        }
    }

    [JsonIgnore]
    public string RowFgBrush
    {
        get
        {
            if (State == "ON_AIR") return "#FFFFFF";
            if (State == "CUED") return IsLightTheme ? "#92400E" : "#F8FAFC";
            if (State == "ERROR") return IsLightTheme ? "#7F1D1D" : "#FEE2E2";
            if (FileMissing) return IsLightTheme ? "#7F1D1D" : "#FECDD3";
            if (IsLiveRow) return IsLightTheme ? "#7F1D1D" : "#FECACA";
            if (State == "DONE") return IsLightTheme ? "#64748B" : "#7B8DA6";
            return IsLightTheme ? "#161A20" : "#E2E8F0";
        }
    }

    [JsonIgnore]
    public bool IsHighlightedRow => State == "ON_AIR" || State == "ERROR" || FileMissing;

    [JsonIgnore]
    public string LogoFgBrush
    {
        get
        {
            if (State == "ON_AIR") return "#FEF08A";
            if (State == "CUED") return IsLightTheme ? "#14532D" : "#A7F3D0";
            if (IsLiveRow || State == "ERROR" || FileMissing) return IsLightTheme ? "#991B1B" : "#FCA5A5";
            return IsLightTheme ? "#854D0E" : "#E2B957";
        }
    }

    [JsonIgnore]
    public string TrimFgBrush
    {
        get
        {
            if (State == "ON_AIR") return "#DCFCE7";
            if (State == "CUED") return IsLightTheme ? "#166534" : "#86EFAC";
            if (IsLiveRow || State == "ERROR" || FileMissing) return IsLightTheme ? "#991B1B" : "#FCA5A5";
            return IsLightTheme ? "#15803D" : "#4ADE80";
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

    public string DateTimeDisplay
    {
        get
        {
            if (Timestamp.Length >= 19 && Timestamp[4] == '-' && Timestamp[7] == '-')
            {
                string yyyy = Timestamp.Substring(0, 4);
                string mm = Timestamp.Substring(5, 2);
                string dd = Timestamp.Substring(8, 2);
                string hhmmss = Timestamp.Substring(11, 8);
                return $"{dd}.{mm}.{yyyy}\n{hhmmss}";
            }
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

public sealed record TransferErrorInfo(string Code, string ShortTitle, string ActionHint);

public static class TransferErrorCatalog
{
    public static TransferErrorInfo Classify(string? status, string? rawError)
    {
        string st = (status ?? "").Trim().ToUpperInvariant();
        string raw = (rawError ?? "").Trim();
        string lo = raw.ToLowerInvariant();

        if (st == "CANCELLED")
            return new("TRF-402", "Operatör İptal Etti", "Transfer kullanıcı tarafından durduruldu/iptal edildi. İsterseniz 'Tekrar Dene' ile yeniden başlatabilirsiniz.");
        if (st == "DEFERRED_ON_AIR")
            return new("TRF-203", "Dosya Yayında Kilitli (ON-AIR / CUED)", "Klip şu an yayında veya sıradaki (CUED) olduğu için 60 saniye ertelendi; yayın geçince otomatik devam eder.");
        if (st is "COMPLETED" or "ALREADY_EXISTS")
            return new("OK", "Başarılı", "Dosya 206 yayın sunucusunda doğrulandı ve yayına hazır.");
        if (st is "COPYING" or "VERIFYING" or "CLAIMED")
            return new("RUN", "Aktarılıyor", "202 servisi dosyayı 206 sunucusuna kopyalıyor / doğruluyor.");
        if (st == "QUEUED")
            return new("QUEUE", "Sırada Bekliyor", "202 servisi uygun transfer slotu açılınca kopyalamaya başlayacak.");

        if (string.IsNullOrWhiteSpace(raw))
        {
            if (st is "DEAD_LETTER" or "FAILED_RETRY")
                return new("TRF-999", "Bilinmeyen Transfer Hatası", "Teknik log kaydını inceleyin veya 'Tekrar Dene' ile yeniden deneyin.");
            return new("INFO", "Bilgi", "");
        }

        // 3xx: 206 FFmpeg / Verification / Integrity errors
        if (lo.Contains("ffmpeg probe rejected") || lo.Contains("rejected copied file"))
        {
            if (lo.Contains("file not found") || lo.Contains("no such file"))
                return new("TRF-301", "206 Doğrulama: Dosya Bulunamadı / Karakter Hatası", "206 motoru kopyalanan dosyayı göremedi (Türkçe karakter veya yol uyumsuzluğu). 206 v1.5.4+ sürümünü ve dosya adını kontrol edin.");
            return new("TRF-302", "206 Doğrulama: Bozuk MXF / Geçersiz Codec", "Kopyalanan MXF dosyası FFmpeg doğrulamasından geçemedi. Kaynak dosyanın 1080i50 XDCAM/MXF sağlamlığını kontrol edin.");
        }
        if (lo.Contains("size mismatch") || lo.Contains("checksum") || lo.Contains("truncated") || lo.Contains("incomplete"))
            return new("TRF-303", "Dosya Boyutu / Bütünlük Uyuşmazlığı", "Kopyalanan dosya boyutu kaynakla eşleşmedi (ağ kesintisi). Tekrar deneyin.");

        // 4xx: Lease / Orchestrator / Cancellation
        if (lo.Contains("lease") || lo.Contains("rejected progress") || lo.Contains("expired"))
            return new("TRF-401", "202 ↔ 100.82 Lease / Oturum Koptu", "Transfer sırasında 202 servisi ile 100.82 arasındaki lease süresi doldu veya iş iptal edildi. Tekrar deneyin.");
        if (lo.Contains("cancelled") || lo.Contains("canceled") || lo.Contains("iptal"))
            return new("TRF-402", "Transfer İptal Edildi", "İş iptal edildi. Gerekirse 'Tekrar Dene' ile yeniden kuyruğa alın.");

        // 2xx: Target 206 disk / lock / SMB write
        if (lo.Contains("in_use") || lo.Contains("on_air") || lo.Contains("cued") || lo.Contains("locked") || lo.Contains("being used by another process"))
            return new("TRF-203", "Hedef Dosya Yayında Kilitli", "Dosya 206 motoru tarafından okunuyor (ON-AIR/CUED). Klip bittikten sonra tekrar deneyin.");
        if (lo.Contains("not enough space") || lo.Contains("disk full") || lo.Contains("free space") || lo.Contains("min free") || lo.Contains("yetersiz"))
            return new("TRF-202", "206 Hedef Disk Alanı Yetersiz", "206 sunucusundaki D:\\Clips diskinde yeterli boş alan yok. Eski klipleri temizleyin.");
        if (lo.Contains("206") && (lo.Contains("9550") || lo.Contains("rpc") || lo.Contains("connection refused") || lo.Contains("actively refused") || lo.Contains("timed out")))
            return new("TRF-501", "206 Motoru RPC Erişim Hatası (Port 9550)", "202 servisi 206:9550 portuna ulaşamıyor. 206 BroadcastEngineService servisinin çalıştığını doğrulayın.");
        // 1xx: Source NAS / MAM not found (MUST be checked BEFORE 2xx ClipsSemTV, because checked-paths list may include backup paths!)
        if (lo.Contains("source file not found") || lo.Contains("not found in mam") || lo.Contains("could not find") || lo.Contains("bulunamad") || lo.Contains("file not found") || lo.Contains("does not exist"))
            return new("TRF-101", "Kaynak Dosya Bulunamadı (Arşiv / MAM)", "Dosya 172.30.6.70 Yayın Arşivi ve MAM yollarında bulunamadı. Dosya adını veya MAM File ID'sini kontrol edin.");

        // 2xx: Target 206 SMB / disk / lock errors
        if (lo.Contains("clipssemtv") || (lo.Contains("206") && (lo.Contains("access") || lo.Contains("denied") || lo.Contains("smb") || lo.Contains("write") || lo.Contains("permission"))))
            return new("TRF-201", "206 Hedef SMB Yazma / Yetki Hatası", "202 servisi \\\\192.168.3.206\\ClipsSemTV paylaşımına yazamıyor. SMB kullanıcı yetkisini ve ağı kontrol edin.");

        if (lo.Contains("network path was not found") || lo.Contains("logon failure") || lo.Contains("access is denied") || lo.Contains("smb") || lo.Contains("172.30.6.70") || lo.Contains("192.168.3.70"))
            return new("TRF-102", "Kaynak Ağ / SMB Erişim Hatası (70 NAS)", "202 servisi 172.30.6.70 / 192.168.3.70 SMB paylaşımına erişemiyor. Ağ bağlantısını ve SMB kimliğini kontrol edin.");

        // 5xx: Service / timeout
        if (lo.Contains("timeout") || lo.Contains("timed out") || lo.Contains("unreachable") || lo.Contains("offline"))
            return new("TRF-502", "Servis / Ağ Zaman Aşımı", "Transfer sırasında ağ veya servis zaman aşımına uğradı. 202 servisini ve ağı kontrol edin.");

        return new("TRF-999", "Genel Transfer Hatası", "Aşağıdaki ham teknik çıktıyı inceleyin ve gerekirse 'Tekrar Dene' butonunu kullanın.");
    }

    public static string ReferenceGuideText =>
        "TRF-101 : Kaynak dosya 70 NAS / MAM yolunda bulunamadı\n" +
        "TRF-102 : Kaynak 70 NAS SMB bağlantı / yetki hatası\n" +
        "TRF-201 : Hedef 206 ClipsSemTV SMB yazma / yetki hatası\n" +
        "TRF-202 : Hedef 206 D:\\Clips disk alanı yetersiz\n" +
        "TRF-203 : Hedef dosya 206'da ON-AIR / CUED kilitli (60s erteleme)\n" +
        "TRF-301 : 206 FFmpeg doğrulama: Dosya bulunamadı / Türkçe karakter\n" +
        "TRF-302 : 206 FFmpeg doğrulama: Bozuk MXF / geçersiz yayın formatı\n" +
        "TRF-303 : Kopyalanan boyut / bütünlük uyuşmazlığı\n" +
        "TRF-401 : 202 ↔ 100.82 lease / oturum zaman aşımı\n" +
        "TRF-402 : Operatör tarafından durduruldu / iptal edildi\n" +
        "TRF-501 : 206 Engine RPC (Port 9550) erişilemiyor\n" +
        "TRF-502 : Ağ / 202 servis zaman aşımı\n" +
        "TRF-999 : Diğer teknik transfer hatası (ham çıktıya bakın)";
}

public sealed class OrchestratorAuditLogDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("severity")] public string Severity { get; set; } = "INFO";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("actor_user")] public string ActorUser { get; set; } = "";
    [JsonPropertyName("actor_device")] public string ActorDevice { get; set; } = "";
    [JsonPropertyName("service_node")] public string ServiceNode { get; set; } = "";
    [JsonPropertyName("target_device")] public string TargetDevice { get; set; } = "";
    [JsonPropertyName("ref_job_id")] public long? RefJobId { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

public sealed class TransferLogRowDto
{
    public string Timestamp { get; set; } = "";
    public string ShortTime => Timestamp.Length >= 19 ? Timestamp.Substring(11, 8) : Timestamp;
    public string Source { get; set; } = "";
    public string Severity { get; set; } = "INFO";
    public string ErrorCode { get; set; } = "INFO";
    public string Message { get; set; } = "";
    public string SortKey { get; set; } = "";

    public string CodeBrush => PlaylistItemDto.IsLightTheme
        ? (ErrorCode.StartsWith("TRF-", StringComparison.Ordinal) ? "#B91C1C" : ErrorCode == "OK" ? "#15803D" : "#0369A1")
        : (ErrorCode.StartsWith("TRF-", StringComparison.Ordinal) ? "#F87171" : ErrorCode == "OK" ? "#4ADE80" : "#38BDF8");

    public string RowBgBrush => PlaylistItemDto.IsLightTheme
        ? Severity switch
        {
            "ERROR" or "FATAL" => "#FEE2E2",
            "WARN" => "#FEF3C7",
            _ => "Transparent"
        }
        : Severity switch
        {
            "ERROR" or "FATAL" => "#2C1518",
            "WARN" => "#2B2414",
            _ => "Transparent"
        };
}

public sealed class TransferMonitorItemDto
{
    public long JobId { get; set; }
    public string ChannelCode { get; set; } = "Semerkand_HD";
    public string TargetDeviceId { get; set; } = "";
    public string TargetFileName { get; set; } = "";

    public bool IsWay => ChannelCode.Contains("WAY", StringComparison.OrdinalIgnoreCase) ||
                         TargetDeviceId.Contains("way", StringComparison.OrdinalIgnoreCase);

    public string ChannelShortLabel => IsWay ? "WAY" : "HD";
    public string ChannelBadgeBg => IsWay
        ? (PlaylistItemDto.IsLightTheme ? "#F3E8FF" : "#3B0764")
        : (PlaylistItemDto.IsLightTheme ? "#DBEAFE" : "#172554");
    public string ChannelBadgeBorder => IsWay ? "#A855F7" : "#3B82F6";
    public string ChannelBadgeFg => IsWay
        ? (PlaylistItemDto.IsLightTheme ? "#7E22CE" : "#D8B4FE")
        : (PlaylistItemDto.IsLightTheme ? "#1D4ED8" : "#93C5FD");
    public string Status { get; set; } = "";
    public double ProgressPct { get; set; }
    public double SpeedMbps { get; set; }
    public long BytesCopied { get; set; }
    public long TotalBytes { get; set; }
    public double ElapsedSeconds { get; set; }
    public double? EtaSeconds { get; set; }
    public string ErrorText { get; set; } = "";
    public string RawError { get; set; } = "";
    public string ErrorCode { get; set; } = "OK";
    public string ErrorTitle { get; set; } = "";
    public string ActionHint { get; set; } = "";
    public string SourcePathHint { get; set; } = "";
    public int? MamFileId { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string BroadcastDate { get; set; } = "";

    public bool IsActive => Status is "COPYING" or "VERIFYING" or "CLAIMED";
    public bool IsQueued => Status is "QUEUED" or "DEFERRED_ON_AIR";
    public bool IsDone => Status == "COMPLETED";
    public bool IsCancelled => Status == "CANCELLED";
    public bool IsError => Status is "FAILED_RETRY" or "DEAD_LETTER";
    public bool CanCancel => Status is "COPYING" or "VERIFYING" or "CLAIMED" or "QUEUED" or "DEFERRED_ON_AIR" or "FAILED_RETRY" or "DEAD_LETTER";
    public bool CanRetry => Status is "DEAD_LETTER" or "FAILED_RETRY" or "DEFERRED_ON_AIR" or "CANCELLED";

    public string StatusBadge => Status switch
    {
        "COPYING" => "AKTARILIYOR",
        "VERIFYING" => "DOĞRULAMA",
        "CLAIMED" => "BAŞLIYOR",
        "QUEUED" => "SIRADA",
        "DEFERRED_ON_AIR" => "ERTELENDİ",
        "COMPLETED" => "TAMAMLANDI",
        "CANCELLED" => "İPTAL",
        "FAILED_RETRY" => "TEKRAR",
        "DEAD_LETTER" => "HATA",
        _ => Status
    };

    public string ProgressLabel => Status switch
    {
        "COMPLETED" => "100% ✓",
        "CANCELLED" => "İPTAL",
        "COPYING" => $"{ProgressPct:F0}%",
        "VERIFYING" => "Doğrulanıyor",
        "CLAIMED" => "Başlıyor...",
        "QUEUED" => "Sırada",
        "DEFERRED_ON_AIR" => "60s Bekle",
        "FAILED_RETRY" or "DEAD_LETTER" => ErrorCode,
        _ => $"{ProgressPct:F0}%"
    };

    public double BarValue => Status == "COMPLETED" ? 100.0 : (Status == "CANCELLED" ? 0.0 : Math.Clamp(ProgressPct, 0.0, 100.0));

    public string SizeText
    {
        get
        {
            if (TotalBytes <= 0 && BytesCopied <= 0) return "--";
            if (Status == "COMPLETED" && TotalBytes > 0) return FormatBytes(TotalBytes);
            if (TotalBytes > 0) return $"{FormatBytes(BytesCopied)} / {FormatBytes(TotalBytes)}";
            return FormatBytes(BytesCopied);
        }
    }

    public string SpeedText => SpeedMbps >= 0.1 ? $"{SpeedMbps:F1} MB/s" : (IsDone && ElapsedSeconds > 0.2 && TotalBytes > 0 ? $"{(TotalBytes / (1024.0 * 1024.0)) / ElapsedSeconds:F1} MB/s" : "--");

    public string TimeEtaText
    {
        get
        {
            if (IsDone) return ElapsedSeconds > 0 ? FormatDuration(ElapsedSeconds) : "Bitti";
            if (IsCancelled) return "İptal";
            if (IsError) return ErrorCode;
            string el = ElapsedSeconds > 0 ? FormatDuration(ElapsedSeconds) : "0s";
            if (EtaSeconds.HasValue && EtaSeconds.Value > 0)
                return $"{el} / ~{FormatDuration(EtaSeconds.Value)}";
            return IsQueued ? "Bekliyor" : el;
        }
    }

    public string StatusBrush => PlaylistItemDto.IsLightTheme
        ? Status switch
        {
            "COMPLETED" => "#15803D",
            "COPYING" or "VERIFYING" or "CLAIMED" => "#166534",
            "QUEUED" or "DEFERRED_ON_AIR" => "#B45309",
            "FAILED_RETRY" or "DEAD_LETTER" => "#B91C1C",
            "CANCELLED" => "#64748B",
            _ => "#475569"
        }
        : Status switch
        {
            "COMPLETED" => "#4ADE80",
            "COPYING" or "VERIFYING" or "CLAIMED" => "#22C55E",
            "QUEUED" or "DEFERRED_ON_AIR" => "#F59E0B",
            "FAILED_RETRY" or "DEAD_LETTER" => "#F87171",
            "CANCELLED" => "#94A3B8",
            _ => "#94A3B8"
        };

    public string BarBrush => Status switch
    {
        "COMPLETED" => "#16A34A",
        "COPYING" or "VERIFYING" or "CLAIMED" => "#22C55E",
        "QUEUED" or "DEFERRED_ON_AIR" => "#D97706",
        "FAILED_RETRY" or "DEAD_LETTER" => "#DC2626",
        "CANCELLED" => "#475569",
        _ => "#64748B"
    };

    public string StatusPillBg => PlaylistItemDto.IsLightTheme
        ? Status switch
        {
            "COPYING" or "VERIFYING" or "CLAIMED" => "#DCFCE7",
            "COMPLETED" => "#D1FAE5",
            "QUEUED" or "DEFERRED_ON_AIR" => "#FEF3C7",
            "FAILED_RETRY" or "DEAD_LETTER" => "#FEE2E2",
            "CANCELLED" => "#E2E8F0",
            _ => "#E2E8F0"
        }
        : Status switch
        {
            "COPYING" or "VERIFYING" or "CLAIMED" => "#14532D",
            "COMPLETED" => "#064E3B",
            "QUEUED" or "DEFERRED_ON_AIR" => "#451A03",
            "FAILED_RETRY" or "DEAD_LETTER" => "#450A0A",
            "CANCELLED" => "#1E293B",
            _ => "#1E293B"
        };

    public string StatusPillBorder => PlaylistItemDto.IsLightTheme
        ? Status switch
        {
            "COPYING" or "VERIFYING" or "CLAIMED" => "#22C55E",
            "COMPLETED" => "#10B981",
            "QUEUED" or "DEFERRED_ON_AIR" => "#F59E0B",
            "FAILED_RETRY" or "DEAD_LETTER" => "#EF4444",
            "CANCELLED" => "#94A3B8",
            _ => "#94A3B8"
        }
        : Status switch
        {
            "COPYING" or "VERIFYING" or "CLAIMED" => "#22C55E",
            "COMPLETED" => "#10B981",
            "QUEUED" or "DEFERRED_ON_AIR" => "#D97706",
            "FAILED_RETRY" or "DEAD_LETTER" => "#EF4444",
            "CANCELLED" => "#475569",
            _ => "#475569"
        };

    public string StatusPillFg => StatusBrush;

    public string PrimaryMetricText
    {
        get
        {
            if (IsActive) return SpeedMbps >= 0.1 ? $"{SpeedMbps:F1} MB/s" : (Status == "VERIFYING" ? "Doğrulanıyor" : "Başlıyor...");
            if (IsDone) return ElapsedSeconds > 0 ? FormatDuration(ElapsedSeconds) : "Bitti";
            if (IsQueued) return Status == "DEFERRED_ON_AIR" ? "60s Bekle" : "Sırada";
            if (IsError) return ErrorCode;
            if (IsCancelled) return "İptal";
            return "--";
        }
    }

    public string SecondaryMetricText
    {
        get
        {
            if (IsActive)
            {
                if (EtaSeconds.HasValue && EtaSeconds.Value > 0) return $"Kalan ~{FormatDuration(EtaSeconds.Value)}";
                return ElapsedSeconds > 0 ? $"Geçen {FormatDuration(ElapsedSeconds)}" : "Hazırlanıyor";
            }
            if (IsDone)
            {
                return ElapsedSeconds > 0.2 && TotalBytes > 0
                    ? $"{(TotalBytes / (1024.0 * 1024.0)) / ElapsedSeconds:F1} MB/s"
                    : "Hazır ✓";
            }
            if (IsQueued) return Status == "DEFERRED_ON_AIR" ? "Yayında kilitli" : "Bekliyor";
            if (IsError) return string.IsNullOrWhiteSpace(ErrorTitle) ? "Hata" : ErrorTitle;
            if (IsCancelled) return "Durduruldu";
            return "";
        }
    }

    public string DiagnosticCopyText
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"CODE={ErrorCode} | JOB=#{JobId} | STATUS={Status} | ATTEMPT={AttemptCount}/{MaxAttempts}");
            sb.AppendLine($"FILE={TargetFileName} | SIZE={SizeText} | SPEED={SpeedText} | DATE={BroadcastDate}");
            if (!string.IsNullOrWhiteSpace(SourcePathHint) || MamFileId.HasValue)
                sb.AppendLine($"SOURCE={(string.IsNullOrWhiteSpace(SourcePathHint) ? "(MAM DB)" : SourcePathHint)} | MAM_ID={(MamFileId?.ToString() ?? "-")}");
            if (!string.IsNullOrWhiteSpace(RawError))
                sb.AppendLine($"RAW_ERROR={RawError}");
            else if (!string.IsNullOrWhiteSpace(ErrorText))
                sb.AppendLine($"DETAIL={ErrorText}");
            return sb.ToString().TrimEnd();
        }
    }

    public string TooltipText => string.IsNullOrWhiteSpace(ErrorText) && string.IsNullOrWhiteSpace(RawError)
        ? $"[{ErrorCode}] {TargetFileName} (İş #{JobId})\nDurum: {StatusBadge} | Boyut: {SizeText} | Hız: {SpeedText} | Süre: {TimeEtaText}"
        : $"[{ErrorCode}] {ErrorTitle}\nDosya: {TargetFileName} (İş #{JobId}, Deneme {AttemptCount}/{MaxAttempts})\nÇözüm: {ActionHint}\nTeknik: {(string.IsNullOrWhiteSpace(RawError) ? ErrorText : RawError)}";

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    public static string FormatDuration(double sec)
    {
        int s = Math.Max(0, (int)Math.Round(sec));
        if (s < 60) return $"{s}s";
        if (s < 3600) return $"{s / 60}d {s % 60:D2}s";
        return $"{s / 3600}sa {(s % 3600) / 60:D2}d";
    }
}
