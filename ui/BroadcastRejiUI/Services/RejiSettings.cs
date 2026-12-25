using System.IO;
using System.Text;
using System.Text.Json;

namespace BroadcastRejiUI.Services;

public sealed class RejiSettings
{
    public string EngineHost { get; set; } = "192.168.3.206";
    public int EnginePort { get; set; } = 9552;
    public string DefaultStartMode { get; set; } = "none";
    public string DefaultEndMode { get; set; } = "none";
    public bool PreviewEnabled { get; set; } = true;
    public bool IsDarkTheme { get; set; } = true;
    public string ProgramsDirectory { get; set; } = "";

    // MAM SQL & Yayın Arşivi arama + Reji hedef paylaşım ayarları
    public string MamServer { get; set; } = "192.168.3.254";
    public string MamDatabase { get; set; } = "LIBEROMAMSK";
    public string MamUser { get; set; } = "semerkand";
    public string MamPassword { get; set; } = "Passw0rd*";
    public string ArchiveShareRoot { get; set; } = @"\\172.30.6.70\tv_yayin_arsiv";
    public string MamShareRoot { get; set; } = @"\\172.30.6.70\tv_mam";
    public string RejiTargetShareUnc { get; set; } = @"\\192.168.3.206\Clips4";

    // 202 Transfer Servisi & Orchestrator Proxy (206 diskine sadece 202 yazar!)
    public bool UseTransferService202 { get; set; } = true;
    public string OrchestratorProxyUrl { get; set; } = "http://192.168.3.202:8091";
    public string OrchestratorApiKey { get; set; } = "";
    public string RejiChannelCode { get; set; } = "Semerkand_REJI";

    public static string AppDir
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BroadcastRejiUI");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public string ResolvedProgramsDir
    {
        get
        {
            string dir = string.IsNullOrWhiteSpace(ProgramsDirectory)
                ? Path.Combine(AppDir, "Programs")
                : ProgramsDirectory;
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static RejiSettings Load()
    {
        try
        {
            string path = Path.Combine(AppDir, "reji_settings.json");
            RejiSettings loaded = File.Exists(path)
                ? (JsonSerializer.Deserialize<RejiSettings>(File.ReadAllText(path, Encoding.UTF8)) ?? new RejiSettings())
                : new RejiSettings();

            // Auto-inherit Orchestrator API key from BroadcastControlUI settings if empty
            if (string.IsNullOrWhiteSpace(loaded.OrchestratorApiKey))
            {
                string ctrlDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BroadcastControlUI");
                foreach (string fn in new[] { "controller_settings.json", "controller_settings_way.json", "settings.json" })
                {
                    string ctrlSettings = Path.Combine(ctrlDir, fn);
                    if (!File.Exists(ctrlSettings)) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(ctrlSettings, Encoding.UTF8));
                    if (doc.RootElement.TryGetProperty("OrchestratorApiKey", out var k) && k.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(k.GetString()))
                        loaded.OrchestratorApiKey = k.GetString()!;
                    if (doc.RootElement.TryGetProperty("OrchestratorUrl", out var u) && u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()))
                        loaded.OrchestratorProxyUrl = u.GetString()!;
                    if (!string.IsNullOrWhiteSpace(loaded.OrchestratorApiKey)) break;
                }
            }
            return loaded;
        }
        catch { }
        return new RejiSettings();
    }

    public void Save()
    {
        try
        {
            string path = Path.Combine(AppDir, "reji_settings.json");
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch { }
    }
}

public sealed class SavedRejiCue
{
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long InFrame { get; set; }
    public long OutFrame { get; set; } = -1;
    public long DurationFrames { get; set; }
    public string StartMode { get; set; } = "none"; // "none" | "hold_first" | "start"
    public string EndMode { get; set; } = "none";   // "none" | "hold_last" | "loop" | "start" | "stop"
    public string GroupName { get; set; } = "Genel";
}

public sealed class SavedRejiProgram
{
    public string ProgramName { get; set; } = "";
    public string SavedAt { get; set; } = "";
    public List<SavedRejiCue> Items { get; set; } = new();
}
