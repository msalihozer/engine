using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BroadcastEngineManager.Services;

/// <summary>
/// Locally persisted Engine Manager connection profiles, infrastructure endpoints,
/// and DPAPI-protected operator/service credentials.
/// </summary>
public sealed class ManagerSettings
{
    public string HdEngineHost { get; set; } = "192.168.3.206";
    public int HdEnginePort { get; set; } = 9550;
    public string HdServiceName { get; set; } = "BroadcastEngineService";

    public string WayEngineHost { get; set; } = "192.168.3.206";
    public int WayEnginePort { get; set; } = 9551;
    public string WayServiceName { get; set; } = "BroadcastEngineServiceWay";

    public string RejiEngineHost { get; set; } = "192.168.3.206";
    public int RejiEnginePort { get; set; } = 9552;
    public string RejiServiceName { get; set; } = "BroadcastEngineServiceReji";

    public string EngineInstallDir { get; set; } = @"C:\Program Files\BroadcastEngine";

    // Connected infrastructure endpoints (editable when installing on a new Engine PC)
    public string TransferServiceHost { get; set; } = "192.168.3.202";
    public int TransferServicePort { get; set; } = 445;
    public string OrchestratorApiUrl { get; set; } = "http://192.168.100.82:8090";
    public string NasMamUnc { get; set; } = @"\\172.30.6.70\tv_mam\HighRes";
    public string NasSetupUnc { get; set; } = @"\\172.30.6.70\tv_it\Sem-Otomasyon-Kurulum";
    public string AllowedControllerNote { get; set; } = "MCR Controller PC (192.168.3.x / 172.30.x.x)";

    // Operator & service account metadata (secrets stored DPAPI-encrypted for current Windows user)
    public string OperatorName { get; set; } = Environment.UserName;
    public string WindowsServiceAccount { get; set; } = "LocalSystem";
    public string NasUsername { get; set; } = "";
    public string NasPasswordProtected { get; set; } = "";
    public string OrchestratorApiKeyProtected { get; set; } = "";

    public bool IsDarkTheme { get; set; } = true;

    public static string SettingsPath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BroadcastEngineManager");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "manager_settings.json");
        }
    }

    public static ManagerSettings Load()
    {
        try
        {
            string path = SettingsPath;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<ManagerSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new ManagerSettings();
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json, Encoding.UTF8);
        }
        catch { }
    }

    public static string ProtectSecret(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            byte[] data = Encoding.UTF8.GetBytes(plain);
            byte[] enc = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }
        catch
        {
            return "";
        }
    }

    public static string UnprotectSecret(string protectedB64)
    {
        if (string.IsNullOrEmpty(protectedB64)) return "";
        try
        {
            byte[] enc = Convert.FromBase64String(protectedB64);
            byte[] data = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch
        {
            return "";
        }
    }
}
