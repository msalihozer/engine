using System.Text.Json.Serialization;

namespace BroadcastTransferService.Models;

public sealed class DeviceDto
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("device_type")] public string DeviceType { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("channel_code")] public string ChannelCode { get; set; } = "";
    [JsonPropertyName("ip_address")] public string IpAddress { get; set; } = "";
    [JsonPropertyName("control_port")] public int ControlPort { get; set; } = 9550;
    [JsonPropertyName("target_clips_unc")] public string TargetClipsUnc { get; set; } = "";
    [JsonPropertyName("sdi_channel")] public int SdiChannel { get; set; } = 1;
    [JsonPropertyName("active")] public bool Active { get; set; } = true;
    [JsonPropertyName("status")] public string Status { get; set; } = "OFFLINE";
}

public sealed class DevicesResponse
{
    [JsonPropertyName("devices")] public List<DeviceDto> Devices { get; set; } = new();
}

public sealed class TransferJobDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("playlist_id")] public long? PlaylistId { get; set; }
    [JsonPropertyName("broadcast_date")] public string BroadcastDate { get; set; } = "";
    [JsonPropertyName("channel_code")] public string ChannelCode { get; set; } = "";
    [JsonPropertyName("target_device_id")] public string TargetDeviceId { get; set; } = "";
    [JsonPropertyName("mam_file_id")] public int? MamFileId { get; set; }
    [JsonPropertyName("lpl_file_id")] public string LplFileId { get; set; } = "";
    [JsonPropertyName("target_file_name")] public string TargetFileName { get; set; } = "";
    [JsonPropertyName("source_path_hint")] public string SourcePathHint { get; set; } = "";
    [JsonPropertyName("resolved_source_path")] public string ResolvedSourcePath { get; set; } = "";
    [JsonPropertyName("dest_path")] public string DestPath { get; set; } = "";
    [JsonPropertyName("priority_air_time")] public string PriorityAirTime { get; set; } = "23:59:59";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("expected_size_bytes")] public long ExpectedSizeBytes { get; set; }
    [JsonPropertyName("attempt_count")] public int AttemptCount { get; set; }
    [JsonPropertyName("max_attempts")] public int MaxAttempts { get; set; }

    // Joined from devices table on /transfers/claim
    [JsonPropertyName("target_ip")] public string TargetIp { get; set; } = "";
    [JsonPropertyName("target_control_port")] public int TargetControlPort { get; set; } = 9550;
    [JsonPropertyName("target_clips_unc")] public string TargetClipsUnc { get; set; } = "";
    [JsonPropertyName("target_role")] public string TargetRole { get; set; } = "MASTER";
}

public sealed class ClaimJobsResponse
{
    [JsonPropertyName("jobs")] public List<TransferJobDto> Jobs { get; set; } = new();
}

public sealed class EngineProbeResult
{
    public bool RpcReachable { get; set; }
    public bool MethodSupported { get; set; } = true;
    public bool Exists { get; set; }
    public long FileSizeBytes { get; set; }
    public bool InUseOnAir { get; set; }
    public bool InUseCued { get; set; }
    public bool SafeToOverwrite { get; set; } = true;
    public bool Valid { get; set; }
    public bool BroadcastCompliant { get; set; }
    public long DurationFrames { get; set; }
    public double ClipsDiskFreeGb { get; set; }
    public long ClipsDiskFreeBytes { get; set; }
    public long ClipsDiskTotalBytes { get; set; }
    public string Error { get; set; } = "";
}

public sealed class EngineStatusSnapshot
{
    public bool Reachable { get; set; }
    public string NodeId { get; set; } = "";
    public string TransportState { get; set; } = "";
    public string ActiveItemTitle { get; set; } = "";
    public string ClipRemainingTc { get; set; } = "";
    public string ProgramTc { get; set; } = "";
    public long OutputDroppedFrames { get; set; }
    public long UnderrunFrames { get; set; }
    public double ProcessRamMb { get; set; }
    public double ProcessCpuPercent { get; set; }
    public double ClipsDiskFreeGb { get; set; }
    public long ClipsDiskTotalBytes { get; set; }
    public bool GenlockLocked { get; set; }
    public string ClipsDirectory { get; set; } = "";
    public string Error { get; set; } = "";
}
