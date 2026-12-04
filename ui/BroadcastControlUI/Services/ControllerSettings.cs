using System.IO;
using System.Text.Json;

namespace BroadcastControlUI.Services;

public sealed class ControllerSettings
{
    public string ChannelName { get; set; } = "Semerkand-TV";
    public string EngineHost { get; set; } = "192.168.3.206";
    public int EnginePort { get; set; } = 9550;
    public int SdiOutputChannel { get; set; } = 1; // Kanal 1 = SDI 1 only (SDI 2 free for Channel 2)

    // Libero MAM SQL Server (192.168.3.254 / LIBEROMAMSK)
    public string MamServer { get; set; } = "192.168.3.254";
    public string MamDatabase { get; set; } = "LIBEROMAMSK";
    public string MamUser { get; set; } = "semerkand";
    public string MamPassword { get; set; } = "Passw0rd*";
    public int MamPlayoutStorageId { get; set; } = 4; // SemTVMain (\\192.168.3.206\ClipsSemTV)
    public bool AutoAssignLogoByCategory { get; set; } = true;

    public static string SettingsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BroadcastControlUI", "controller_settings.json");

    public static ControllerSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var cfg = JsonSerializer.Deserialize<ControllerSettings>(json);
                if (cfg != null) return cfg;
            }
        }
        catch { }
        return new ControllerSettings();
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch { }
    }
}
