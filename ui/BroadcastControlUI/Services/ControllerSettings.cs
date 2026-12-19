using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BroadcastControlUI.Services;

public sealed class ClockPresetDto
{
    public string Name { get; set; } = "";
    public int X { get; set; } = 1665;
    public int Y { get; set; } = 250;
    public string FontFamily { get; set; } = "Segoe UI";
    public int FontSize { get; set; } = 38;
    public string Format { get; set; } = "HH:mm:ss";
    public string TextColor { get; set; } = "#FFFFFF";
    public bool Bold { get; set; } = true;
    public bool BoxEnabled { get; set; } = false;
    public bool ShadowEnabled { get; set; } = true;

    public string Summary => $"{Name}  ({X},{Y} • {Format} • {FontSize}px)";
}

public sealed class ImsakiyePresetDto
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public int OffsetX { get; set; } = 0;
    public int OffsetY { get; set; } = 0;
    public int Opacity { get; set; } = 100;
    public int FadeMs { get; set; } = 400;

    public string Summary => $"{Name}  (X:{OffsetX}, Y:{OffsetY})";
}

public sealed class ControllerSettings
{
    public string ChannelName { get; set; } = "Semerkand-TV";
    public string Language { get; set; } = "TR"; // "TR" (Türkçe) | "EN" (English)
    public string Theme { get; set; } = "DARK";  // "DARK" (Koyu) | "LIGHT" (Açık)
    public string EngineHost { get; set; } = "192.168.3.206";
    public int EnginePort { get; set; } = 9550;
    public int SdiOutputChannel { get; set; } = 1; // Kanal 1 = SDI 1 only (SDI 2 free for Channel 2)

    // Yedek Sistem (Backup / Failover) Adresleri (207 şu an pasif — hazır olunca Ayarlar'dan aktif edilir)
    public string BackupEngineHost { get; set; } = "192.168.3.207";
    public int BackupEnginePort { get; set; } = 9550;
    public bool AutoFailoverToBackup { get; set; } = false;
    public string BackupControllerUrl { get; set; } = "";
    public string BackupServiceUrl { get; set; } = "";

    // Libero MAM SQL Server (192.168.3.254 / LIBEROMAMSK)
    public string MamServer { get; set; } = "192.168.3.254";
    public string MamDatabase { get; set; } = "LIBEROMAMSK";
    public string MamUser { get; set; } = "semerkand";
    public string MamPassword { get; set; } = "Passw0rd*";
    public int MamPlayoutStorageId { get; set; } = 4; // SemTVMain (\\192.168.3.206\ClipsSemTV)
    public bool AutoAssignLogoByCategory { get; set; } = true;

    // Centralized Orchestrator via 202 Proxy (http://192.168.3.202:8091) or direct (http://192.168.100.82:8090)
    public string OrchestratorUrl { get; set; } = "http://192.168.3.202:8091";
    public string OrchestratorApiKey { get; set; } = "";
    public string ControllerDeviceId { get; set; } = $"mcr-ctrl-{Environment.MachineName.ToLowerInvariant()}";
    public string PlaylistChannelCode { get; set; } = "Semerkand_HD";
    public string PlaylistShareRoot { get; set; } = @"\\172.30.6.70\tv_it\Yayin_Listeleri";
    public string ArchiveShareRoot { get; set; } = @"\\172.30.6.70\tv_yayin_arsiv";
    public string MamShareRoot { get; set; } = @"\\172.30.6.70\tv_mam";

    // Optional Windows SMB credentials for accessing playlist/archive shares from non-domain PCs
    // Password is encrypted locally via Windows DPAPI (CurrentUser) and NEVER stored in plaintext.
    public string SmbUsername { get; set; } = @"merkez\tv.admin";
    public string SmbPasswordDpapi { get; set; } = "";
    public bool AutoCheckOnStartup { get; set; } = true;
    public bool AlarmSoundEnabled { get; set; } = true;
    public bool AutoDiskCleanupEnabled { get; set; } = false;
    public int AutoDiskCleanupThresholdGb { get; set; } = 500;
    public int AutoDiskCleanupMinAgeHours { get; set; } = 24;
    public string LastDiskCleanupSummary { get; set; } = "";
    public List<string> HiddenPlaylistColumns { get; set; } = new();
    public List<ClockPresetDto> ClockPresets { get; set; } = new();
    public List<ImsakiyePresetDto> ImsakiyePresets { get; set; } = new();

    [JsonIgnore]
    public string ProfileKey { get; set; } = "hd";

    [JsonIgnore]
    public bool IsWayChannel => string.Equals(ProfileKey, "way", StringComparison.OrdinalIgnoreCase) ||
                                PlaylistChannelCode.Contains("WAY", StringComparison.OrdinalIgnoreCase);

    public static string ActiveProfile { get; set; } = "hd";
    public static bool SingleChannelMode { get; set; } = false;
    public static bool OpenEngineSettingsOnLaunch { get; set; } = false;
    public static bool IsWayProfile => string.Equals(ActiveProfile, "way", StringComparison.OrdinalIgnoreCase);

    public static string PrimarySettingsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BroadcastControlUI", "controller_settings.json");

    public static string GetSettingsFilePath(string profile) =>
        string.Equals(profile, "way", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BroadcastControlUI", "controller_settings_way.json")
            : PrimarySettingsFilePath;

    public static string SettingsFilePath => GetSettingsFilePath(ActiveProfile);

    public string GetSmbPassword()
    {
        if (string.IsNullOrWhiteSpace(SmbPasswordDpapi)) return "";
        try
        {
            byte[] enc = Convert.FromBase64String(SmbPasswordDpapi);
            byte[] plain = DpapiUnprotect(enc);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return "";
        }
    }

    public void SetSmbPassword(string plainPassword)
    {
        if (string.IsNullOrEmpty(plainPassword))
        {
            SmbPasswordDpapi = "";
            return;
        }
        try
        {
            byte[] enc = DpapiProtect(Encoding.UTF8.GetBytes(plainPassword));
            SmbPasswordDpapi = Convert.ToBase64String(enc);
        }
        catch
        {
            SmbPasswordDpapi = "";
        }
    }

    public static ControllerSettings Load() => LoadForProfile(ActiveProfile);

    public static ControllerSettings LoadForProfile(string profile)
    {
        string prof = string.Equals(profile, "way", StringComparison.OrdinalIgnoreCase) ? "way" : "hd";
        string path = GetSettingsFilePath(prof);
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<ControllerSettings>(json);
                if (cfg != null)
                {
                    cfg.ProfileKey = prof;
                    return cfg;
                }
            }
        }
        catch { }

        var fresh = new ControllerSettings { ProfileKey = prof };
        if (prof == "way")
        {
            // Inherit shared Orchestrator API key, MAM SQL, SMB credentials & theme from HD profile so WAY works out-of-the-box!
            try
            {
                if (File.Exists(PrimarySettingsFilePath))
                {
                    var hd = JsonSerializer.Deserialize<ControllerSettings>(File.ReadAllText(PrimarySettingsFilePath));
                    if (hd != null)
                    {
                        fresh.Language = hd.Language;
                        fresh.Theme = hd.Theme;
                        fresh.EngineHost = hd.EngineHost;
                        fresh.MamServer = hd.MamServer;
                        fresh.MamDatabase = hd.MamDatabase;
                        fresh.MamUser = hd.MamUser;
                        fresh.MamPassword = hd.MamPassword;
                        fresh.OrchestratorUrl = hd.OrchestratorUrl;
                        fresh.OrchestratorApiKey = hd.OrchestratorApiKey;
                        fresh.PlaylistShareRoot = hd.PlaylistShareRoot;
                        fresh.ArchiveShareRoot = hd.ArchiveShareRoot;
                        fresh.MamShareRoot = hd.MamShareRoot;
                        fresh.SmbUsername = hd.SmbUsername;
                        fresh.SmbPasswordDpapi = hd.SmbPasswordDpapi;
                    }
                }
            }
            catch { }

            fresh.ChannelName = "Semerkand-WAY";
            fresh.EnginePort = 9551;
            fresh.SdiOutputChannel = 2;
            fresh.PlaylistChannelCode = "Semerkand_WAY";
            fresh.ControllerDeviceId = $"mcr-ctrl-way-{Environment.MachineName.ToLowerInvariant()}";
            fresh.AutoFailoverToBackup = false;
            fresh.Save();
        }
        return fresh;
    }

    public void Save()
    {
        try
        {
            string path = GetSettingsFilePath(ProfileKey);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch { }
    }

    #region Native Windows DPAPI (crypt32.dll)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] DpapiProtect(byte[] data)
    {
        var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, inBlob.pbData, data.Length);
            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("CryptProtectData failed");
            try
            {
                byte[] res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    private static byte[] DpapiUnprotect(byte[] data)
    {
        var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, inBlob.pbData, data.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("CryptUnprotectData failed");
            try
            {
                byte[] res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }
    #endregion
}
