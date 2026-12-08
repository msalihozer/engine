using System.Text.Json;
using System.Text.Json.Nodes;
using BroadcastTransferService.Models;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Services;

/// <summary>
/// Thread-safe live configuration holder + appsettings.json saver so changes made in the
/// built-in Config Web UI (http://127.0.0.1:9560/) take effect IMMEDIATELY without restarting the service.
/// </summary>
public sealed class LiveConfigStore
{
    private readonly object _lock = new();
    private TransferServiceOptions _current;

    public string ConfigFilePath { get; }
    public event Action<TransferServiceOptions>? Changed;

    public LiveConfigStore(IOptions<TransferServiceOptions> initial)
    {
        _current = initial.Value;
        ConfigFilePath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
    }

    public TransferServiceOptions Current
    {
        get { lock (_lock) return _current; }
    }

    public void SaveAndApply(TransferServiceOptions updated)
    {
        lock (_lock)
        {
            JsonObject root;
            if (File.Exists(ConfigFilePath))
            {
                try
                {
                    root = JsonNode.Parse(File.ReadAllText(ConfigFilePath)) as JsonObject ?? new JsonObject();
                }
                catch
                {
                    root = new JsonObject();
                }
            }
            else
            {
                root = new JsonObject();
            }

            if (root["Logging"] == null)
            {
                root["Logging"] = JsonNode.Parse("""{"LogLevel":{"Default":"Information","Microsoft.Hosting.Lifetime":"Information"}}""");
            }

            root[TransferServiceOptions.SectionName] = JsonSerializer.SerializeToNode(updated);

            string json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            string tmp = ConfigFilePath + ".tmp";
            File.WriteAllText(tmp, json, System.Text.Encoding.UTF8);
            File.Move(tmp, ConfigFilePath, overwrite: true);

            _current = updated;
        }

        Changed?.Invoke(updated);
    }
}
