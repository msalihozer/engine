namespace BroadcastTransferService.Models;

public sealed class TransferServiceOptions
{
    public const string SectionName = "TransferService";

    public string NodeId { get; set; } = "transfer-202";
    public string DisplayName { get; set; } = "Broadcast Transfer Service (202)";
    public string ChannelCode { get; set; } = "Semerkand_HD";
    public string LocalIp { get; set; } = "192.168.3.202";
    public string OrchestratorUrl { get; set; } = "http://192.168.100.82:8090";
    public string TransferApiKey { get; set; } = "";
    public string LogDirectory { get; set; } = @"C:\ProgramData\BroadcastTransferService\logs";
    public int ConfigUiPort { get; set; } = 9560;
    public int ProxyPort { get; set; } = 8091;

    // Configurable media storage roots (checked at startup & editable in Web Config UI)
    public string MamHighResRoot { get; set; } = @"\\192.168.3.70\tv_mam\HighRes";
    public string ArchiveRoot { get; set; } = @"\\172.30.6.70\tv_yayin_arsiv";
    public string SharedLogRootUnc { get; set; } = @"\\172.30.6.70\tv_it\Sem-Otomasyon-Log";
    public double AudioSilenceThresholdDbfs { get; set; } = -60.0;
    public double AudioSilenceAlertSeconds { get; set; } = 10.0;

    public int MaxConcurrentTransfers { get; set; } = 3;
    public double MaxBandwidthMBps { get; set; } = 0.0; // 0 = Otomatik Ağ Adaptif (tavansız, yoğunluğa ve önceliğe göre dinamik)
    public double MinTargetFreeSpaceGb { get; set; } = 50.0;
    public int CopyChunkBytes { get; set; } = 4 * 1024 * 1024;
    public int LeaseSeconds { get; set; } = 90;
    public int PollIntervalMs { get; set; } = 2000;
    public int HeartbeatIntervalSeconds { get; set; } = 10;

    public MamSqlOptions MamSql { get; set; } = new();
    public SmbCredentialsOptions SmbCredentials { get; set; } = new();
    public Dictionary<string, string> HostRewrites { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["10.34.203.254"] = "172.30.6.70"
    };
    public Dictionary<string, string> TargetShareOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["playout-206-master"] = @"\\192.168.3.206\ClipsSemTV",
        ["playout-206-way"] = @"\\192.168.3.206\Clips2"
    };
    public ManifestWatchOptions ManifestWatch { get; set; } = new();
}

public sealed class MamSqlOptions
{
    public string Server { get; set; } = "192.168.3.254";
    public string Database { get; set; } = "LIBEROMAMSK";
    public string User { get; set; } = "semerkand";
    public string Password { get; set; } = "Passw0rd*";
    public int HighResStorageId { get; set; } = 1;
    public bool AllowBackupStorageFallback { get; set; } = false; // 207 şu an canlı Libero yayında — aktif edilmez!
    public int[] FallbackBackupStorageIds { get; set; } = [];
}

public sealed class SmbCredentialPair
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public sealed class SmbCredentialsOptions
{
    public string Username { get; set; } = @"merkez\tv.admin";
    public string Password { get; set; } = "";

    public Dictionary<string, SmbCredentialPair> HostCredentials { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ManifestWatchOptions
{
    public bool Enabled { get; set; } = true;
    public string RootUnc { get; set; } = @"\\172.30.6.70\tv_it\Yayin_Listeleri";
    public string[] Channels { get; set; } = ["Semerkand_HD", "Semerkand_WAY"];
    public int PollIntervalSeconds { get; set; } = 60;
    public bool AutoEnqueueMissing { get; set; } = false;
}
