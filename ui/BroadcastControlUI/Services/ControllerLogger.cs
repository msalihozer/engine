using System.IO;
using BroadcastControlUI.Models;

namespace BroadcastControlUI.Services;

/// <summary>
/// Thread-safe daily file + in-memory logger for BroadcastControlUI (Controller).
/// Writes grouped logs to %LocalAppData%\BroadcastControlUI\logs\YYYY-MM-DD\.
/// </summary>
public sealed class ControllerLogger
{
    private readonly object _lock = new();
    private readonly LinkedList<LogEntryDto> _entries = new();
    private const int MaxEntries = 500;
    private string _currentDate = "";
    private string _dayDir = "";

    public string LogRootDir { get; }

    public ControllerLogger()
    {
        LogRootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BroadcastControlUI",
            ControllerSettings.IsWayProfile ? "logs_way" : "logs");
        try { Directory.CreateDirectory(LogRootDir); } catch { }
    }

    public string CurrentDayDir
    {
        get { lock (_lock) return string.IsNullOrEmpty(_dayDir) ? LogRootDir : _dayDir; }
    }

    public void Info(string component, string message) => Log("INFO", component, message);
    public void Warn(string component, string message) => Log("WARN", component, message);
    public void Error(string component, string message) => Log("ERROR", component, message);

    public void Log(string level, string component, string message)
    {
        var now = DateTime.Now;
        string dateStr = now.ToString("yyyy-MM-dd");
        string ts = now.ToString("yyyy-MM-dd HH:mm:ss.fff");

        var entry = new LogEntryDto
        {
            Timestamp = ts,
            Level = level,
            Category = "CONTROLLER",
            Component = component,
            Message = message
        };

        string line = $"{ts} | {level,-5} | CONTROLLER | {component,-14} | {message}{Environment.NewLine}";

        lock (_lock)
        {
            _entries.AddLast(entry);
            while (_entries.Count > MaxEntries)
                _entries.RemoveFirst();

            try
            {
                if (_currentDate != dateStr || string.IsNullOrEmpty(_dayDir))
                {
                    _currentDate = dateStr;
                    _dayDir = Path.Combine(LogRootDir, dateStr);
                    Directory.CreateDirectory(_dayDir);
                }

                string mainFile = Path.Combine(_dayDir, "controller.log");
                EnsureHeader(mainFile, "CONTROLLER OPERATOR & BAGLANTI GUNLUGU");
                File.AppendAllText(mainFile, line);

                if (level == "WARN" || level == "ERROR" || level == "FATAL")
                {
                    string errFile = Path.Combine(_dayDir, "controller_alarms.log");
                    EnsureHeader(errFile, "CONTROLLER UYARI VE HATALAR");
                    File.AppendAllText(errFile, line);
                }
            }
            catch
            {
                // Never crash UI on disk write error
            }
        }
    }

    private static void EnsureHeader(string path, string title)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            File.AppendAllText(path,
                "# ==========================================================================\r\n" +
                $"# Broadcast Controller — {title}\r\n" +
                "# Tarih/Saat              | Seviye | Grup       | Kaynak         | Aciklama\r\n" +
                "# ==========================================================================\r\n");
        }
    }

    public List<LogEntryDto> GetEntries()
    {
        lock (_lock)
        {
            return new List<LogEntryDto>(_entries);
        }
    }
}
