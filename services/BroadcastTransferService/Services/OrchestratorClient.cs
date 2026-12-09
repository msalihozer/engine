using System.Net.Http.Json;
using System.Text.Json;
using BroadcastTransferService.Models;

namespace BroadcastTransferService.Services;

public sealed class OrchestratorClient : IDisposable
{
    private readonly LiveConfigStore _cfg;
    private readonly object _httpLock = new();
    private HttpClient _http;

    public OrchestratorClient(LiveConfigStore cfg)
    {
        _cfg = cfg;
        _http = CreateClient(cfg.Current);
        _cfg.Changed += OnConfigChanged;
    }

    private void OnConfigChanged(TransferServiceOptions opt)
    {
        var fresh = CreateClient(opt);
        HttpClient old;
        lock (_httpLock)
        {
            old = _http;
            _http = fresh;
        }
        try { old.Dispose(); } catch { }
    }

    private static HttpClient CreateClient(TransferServiceOptions opt)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        string baseUrl = string.IsNullOrWhiteSpace(opt.OrchestratorUrl)
            ? "http://192.168.100.82:8090"
            : opt.OrchestratorUrl.Trim().TrimEnd('/');
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        if (!string.IsNullOrWhiteSpace(opt.TransferApiKey))
            client.DefaultRequestHeaders.Add("X-API-Key", opt.TransferApiKey.Trim());
        client.DefaultRequestHeaders.Add("X-Actor-User", "svc-transfer");
        client.DefaultRequestHeaders.Add("X-Actor-Device", opt.NodeId);
        client.DefaultRequestHeaders.Add("X-Service-Node", opt.NodeId);
        return client;
    }

    private HttpClient Client { get { lock (_httpLock) return _http; } }

    public void Dispose()
    {
        _cfg.Changed -= OnConfigChanged;
        lock (_httpLock) _http.Dispose();
    }

    public async Task<bool> SendHeartbeatAsync(
        string deviceId,
        string displayName,
        string deviceType,
        string role,
        string channelCode,
        string? ipAddress,
        int? controlPort,
        string status,
        Dictionary<string, object?> telemetry,
        CancellationToken ct)
    {
        var payload = new
        {
            device_id = deviceId,
            display_name = displayName,
            device_type = deviceType,
            role,
            channel_code = channelCode,
            ip_address = ipAddress,
            control_port = controlPort,
            status,
            telemetry
        };
        using var resp = await Client.PostAsJsonAsync("api/v1/devices/heartbeat", payload, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<List<DeviceDto>> GetEngineDevicesAsync(CancellationToken ct)
    {
        using var resp = await Client.GetAsync("api/v1/devices?device_type=ENGINE&active_only=true", ct);
        resp.EnsureSuccessStatusCode();
        var data = await resp.Content.ReadFromJsonAsync<DevicesResponse>(cancellationToken: ct);
        return data?.Devices ?? new List<DeviceDto>();
    }

    public async Task<List<TransferJobDto>> ClaimJobsAsync(int maxJobs, CancellationToken ct)
    {
        var opt = _cfg.Current;
        var payload = new
        {
            worker_node = opt.NodeId,
            max_jobs = maxJobs,
            lease_seconds = opt.LeaseSeconds
        };
        using var resp = await Client.PostAsJsonAsync("api/v1/transfers/claim", payload, ct);
        resp.EnsureSuccessStatusCode();
        var data = await resp.Content.ReadFromJsonAsync<ClaimJobsResponse>(cancellationToken: ct);
        return data?.Jobs ?? new List<TransferJobDto>();
    }

    public async Task<(bool Ok, bool LeaseLostOrCancelled)> ReportProgressAsync(
        long jobId,
        string status,
        string? resolvedSourcePath,
        string? destPath,
        long bytesCopied,
        long totalBytes,
        double speedMbps,
        CancellationToken ct)
    {
        var opt = _cfg.Current;
        var payload = new
        {
            worker_node = opt.NodeId,
            status,
            resolved_source_path = resolvedSourcePath,
            dest_path = destPath,
            bytes_copied = bytesCopied,
            total_bytes = totalBytes,
            speed_mbps = Math.Round(speedMbps, 2),
            lease_seconds = Math.Max(60, opt.LeaseSeconds)
        };
        try
        {
            using var resp = await Client.PostAsJsonAsync($"api/v1/transfers/{jobId}/progress", payload, ct);
            if (resp.IsSuccessStatusCode) return (true, false);
            if (resp.StatusCode == System.Net.HttpStatusCode.Conflict) return (false, true);
            return (false, false);
        }
        catch
        {
            // Transient network hiccup — do NOT treat as lease lost
            return (false, false);
        }
    }

    public async Task CompleteJobAsync(
        long jobId,
        string status,
        string resolvedSourcePath,
        string destPath,
        long totalBytes,
        string sourceHash,
        string destHash,
        bool engineProbeOk,
        string note,
        CancellationToken ct)
    {
        var opt = _cfg.Current;
        var payload = new
        {
            worker_node = opt.NodeId,
            status,
            resolved_source_path = resolvedSourcePath,
            dest_path = destPath,
            total_bytes = totalBytes,
            source_sample_sha256 = sourceHash,
            dest_sample_sha256 = destHash,
            engine_probe_ok = engineProbeOk,
            note
        };
        using var resp = await Client.PostAsJsonAsync($"api/v1/transfers/{jobId}/complete", payload, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task FailJobAsync(
        long jobId,
        string errorMessage,
        bool deferredOnAir = false,
        bool permanent = false,
        int? retryAfterSeconds = null,
        CancellationToken ct = default)
    {
        var opt = _cfg.Current;
        var payload = new
        {
            worker_node = opt.NodeId,
            error_message = errorMessage,
            deferred_on_air = deferredOnAir,
            permanent,
            retry_after_seconds = retryAfterSeconds
        };
        using var resp = await Client.PostAsJsonAsync($"api/v1/transfers/{jobId}/fail", payload, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<JsonDocument?> SyncPlaylistAsync(object payload, CancellationToken ct)
    {
        using var resp = await Client.PostAsJsonAsync("api/v1/playlists/sync", payload, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    public async Task EnqueueTransfersAsync(object payload, CancellationToken ct)
    {
        using var resp = await Client.PostAsJsonAsync("api/v1/transfers/enqueue", payload, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task PostAuditAsync(
        string severity,
        string category,
        string action,
        string message,
        string targetDevice = "",
        long? refJobId = null,
        Dictionary<string, object?>? details = null,
        CancellationToken ct = default)
    {
        try
        {
            var payload = new
            {
                severity,
                category,
                action,
                target_device = targetDevice,
                ref_job_id = refJobId,
                message,
                details = details ?? new Dictionary<string, object?>()
            };
            using var resp = await Client.PostAsJsonAsync("api/v1/audit", payload, ct);
        }
        catch { }
    }

    public async Task<bool> PostAsRunEventAsync(object payload, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client.PostAsJsonAsync("api/v1/as-run", payload, ct);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> PostOverlayEventAsync(object payload, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client.PostAsJsonAsync("api/v1/overlays", payload, ct);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> PostTechnicalEventAsync(object payload, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client.PostAsJsonAsync("api/v1/technical-events", payload, ct);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> PostSystemEventAsync(object payload, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client.PostAsJsonAsync("api/v1/system-events", payload, ct);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public sealed record RolloverBoundaryDto(long Id, string ChannelCode, string BroadcastDate, string ListLabel, string FirstItemId, DateTimeOffset CreatedAt);

    public async Task<List<RolloverBoundaryDto>> GetPendingRolloverBoundariesAsync(string channelCode, CancellationToken ct = default)
    {
        var list = new List<RolloverBoundaryDto>();
        try
        {
            using var resp = await Client.GetAsync($"api/v1/playlists/rollover-boundaries?channel_code={Uri.EscapeDataString(channelCode)}&status=PENDING", ct);
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("boundaries", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var b in arr.EnumerateArray())
            {
                long id = b.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out long lid) ? lid : 0;
                string ch = b.TryGetProperty("channel_code", out var cEl) ? (cEl.GetString() ?? "") : "";
                string bd = b.TryGetProperty("broadcast_date", out var dEl) ? (dEl.GetString() ?? "") : "";
                string lbl = b.TryGetProperty("list_label", out var lEl) ? (lEl.GetString() ?? "") : "";
                string fid = b.TryGetProperty("first_item_id", out var fEl) ? (fEl.GetString() ?? "") : "";
                DateTimeOffset created = b.TryGetProperty("created_at", out var crEl) && DateTimeOffset.TryParse(crEl.GetString(), out var dt) ? dt : DateTimeOffset.UtcNow;
                if (id > 0 && !string.IsNullOrWhiteSpace(fid))
                    list.Add(new RolloverBoundaryDto(id, ch, bd, lbl, fid, created));
            }
        }
        catch { }
        return list;
    }

    public async Task CompleteRolloverBoundaryAsync(long boundaryId, string status, int purgedCount, CancellationToken ct = default)
    {
        try
        {
            using var _ = await Client.PostAsJsonAsync($"api/v1/playlists/rollover-boundaries/{boundaryId}/complete",
                new { status, purged_count = purgedCount }, ct);
        }
        catch { }
    }
}
