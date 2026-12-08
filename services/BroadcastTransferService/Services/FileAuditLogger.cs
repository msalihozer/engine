using System.Text;
using BroadcastTransferService.Models;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Services;

/// <summary>
/// Thread-safe daily file logger so 202 operators can always inspect transfer & error history locally
/// even if the Orchestrator network is momentarily unreachable.
/// </summary>
public sealed class FileAuditLogger
{
    private readonly string _logDir;
    private readonly object _sync = new();

    public FileAuditLogger(IOptions<TransferServiceOptions> options)
    {
        _logDir = string.IsNullOrWhiteSpace(options.Value.LogDirectory)
            ? @"C:\ProgramData\BroadcastTransferService\logs"
            : options.Value.LogDirectory;
        try
        {
            Directory.CreateDirectory(_logDir);
        }
        catch { }
    }

    public void Info(string component, string message) => Write("INFO", component, message);
    public void Warn(string component, string message) => Write("WARN", component, message);
    public void Error(string component, string message) => Write("ERROR", component, message);

    public string[] ReadRecentLines(int maxLines = 40)
    {
        lock (_sync)
        {
            try
            {
                string path = Path.Combine(_logDir, $"transfer_{DateTime.Now:yyyy-MM-dd}.log");
                if (!File.Exists(path)) return Array.Empty<string>();
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                return lines.Length <= maxLines ? lines : lines[^maxLines..];
            }
            catch
            {
                return Array.Empty<string>();
            }
        }
    }

    private void Write(string level, string component, string message)
    {
        var now = DateTime.Now;
        string line = $"{now:yyyy-MM-dd HH:mm:ss.fff} | {level,-5} | {component,-16} | {message}";
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(_logDir);
                string path = Path.Combine(_logDir, $"transfer_{now:yyyy-MM-dd}.log");
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }
}
