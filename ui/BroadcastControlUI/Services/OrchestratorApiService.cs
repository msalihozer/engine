using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BroadcastControlUI.Models;

namespace BroadcastControlUI.Services;

public sealed class OrchestratorDeviceDto
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("device_type")] public string DeviceType { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("ip_address")] public string IpAddress { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "OFFLINE";
    [JsonPropertyName("last_seen_at")] public string? LastSeenAt { get; set; }
    [JsonPropertyName("telemetry_json")] public JsonElement TelemetryJson { get; set; }
}

public sealed class OrchestratorTransferJobDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("playlist_id")] public long? PlaylistId { get; set; }
    [JsonPropertyName("broadcast_date")] public string BroadcastDate { get; set; } = "";
    [JsonPropertyName("channel_code")] public string ChannelCode { get; set; } = "";
    [JsonPropertyName("target_device_id")] public string TargetDeviceId { get; set; } = "";
    [JsonPropertyName("lpl_file_id")] public string LplFileId { get; set; } = "";
    [JsonPropertyName("target_file_name")] public string TargetFileName { get; set; } = "";
    [JsonPropertyName("mam_file_id")] public int? MamFileId { get; set; }
    [JsonPropertyName("source_path_hint")] public string SourcePathHint { get; set; } = "";
    [JsonPropertyName("resolved_source_path")] public string ResolvedSourcePath { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("progress_pct")] public double ProgressPct { get; set; }
    [JsonPropertyName("speed_mbps")] public double SpeedMbps { get; set; }
    [JsonPropertyName("bytes_copied")] public long BytesCopied { get; set; }
    [JsonPropertyName("total_bytes")] public long TotalBytes { get; set; }
    [JsonPropertyName("expected_size_bytes")] public long ExpectedSizeBytes { get; set; }
    [JsonPropertyName("attempt_count")] public int AttemptCount { get; set; }
    [JsonPropertyName("max_attempts")] public int MaxAttempts { get; set; }
    [JsonPropertyName("worker_node")] public string WorkerNode { get; set; } = "";
    [JsonPropertyName("last_error")] public string LastError { get; set; } = "";
    [JsonPropertyName("created_at")] public string? CreatedAt { get; set; }
    [JsonPropertyName("started_at")] public string? StartedAt { get; set; }
    [JsonPropertyName("completed_at")] public string? CompletedAt { get; set; }
    [JsonPropertyName("updated_at")] public string? UpdatedAt { get; set; }
}

public sealed class OrchestratorSyncResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public bool Changed { get; set; }
    public long? PlaylistId { get; set; }
    public int VersionNo { get; set; }
    public List<string> AddedFiles { get; set; } = new();
    public List<string> RemovedFiles { get; set; } = new();
}

public sealed class OrchestratorApiService : IDisposable
{
    private ControllerSettings _settings;
    private HttpClient _http;

    public OrchestratorApiService(ControllerSettings settings)
    {
        _settings = settings;
        _http = BuildClient(settings);
    }

    public void UpdateSettings(ControllerSettings settings)
    {
        _settings = settings;
        var old = _http;
        _http = BuildClient(settings);
        try { old.Dispose(); } catch { }
    }

    private static HttpClient BuildClient(ControllerSettings s)
    {
        string baseUrl = string.IsNullOrWhiteSpace(s.OrchestratorUrl)
            ? "http://192.168.100.82:8090"
            : s.OrchestratorUrl.Trim().TrimEnd('/');
        var client = new HttpClient
        {
            BaseAddress = new Uri(baseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        if (!string.IsNullOrWhiteSpace(s.OrchestratorApiKey))
            client.DefaultRequestHeaders.Add("X-API-Key", s.OrchestratorApiKey.Trim());
        client.DefaultRequestHeaders.Add("X-Actor-User", Environment.UserName);
        client.DefaultRequestHeaders.Add("X-Actor-Device", s.ControllerDeviceId);
        return client;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.OrchestratorUrl) &&
                                !string.IsNullOrWhiteSpace(_settings.OrchestratorApiKey);

    public async Task<(bool Ok, string Message, List<OrchestratorDeviceDto> Devices)> CheckHealthAndDevicesAsync()
    {
        try
        {
            using var hResp = await _http.GetAsync("api/v1/health");
            if (!hResp.IsSuccessStatusCode)
                return (false, $"Orchestrator HTTP {(int)hResp.StatusCode}", new());

            if (string.IsNullOrWhiteSpace(_settings.OrchestratorApiKey))
                return (false, "Orchestrator ayakta fakat CONTROLLER_API_KEY girilmemiş (Ayarlar'dan girin).", new());

            using var dResp = await _http.GetAsync("api/v1/devices");
            if (!dResp.IsSuccessStatusCode)
                return (false, $"API Anahtarı reddedildi (HTTP {(int)dResp.StatusCode}) — CONTROLLER_API_KEY kontrol edin.", new());

            using var doc = JsonDocument.Parse(await dResp.Content.ReadAsStringAsync());
            var devices = new List<OrchestratorDeviceDto>();
            if (doc.RootElement.TryGetProperty("devices", out var arr))
            {
                devices = JsonSerializer.Deserialize<List<OrchestratorDeviceDto>>(arr.GetRawText()) ?? new();
            }
            return (true, $"Orchestrator Bağlı ({devices.Count} cihaz)", devices);
        }
        catch (Exception ex)
        {
            return (false, $"Orchestrator erişilemedi: {ex.Message}", new());
        }
    }

    public async Task SendControllerHeartbeatAsync(bool engineConnected)
    {
        if (!IsConfigured) return;
        try
        {
            var payload = new
            {
                device_id = _settings.ControllerDeviceId,
                display_name = $"MCR Controller ({Environment.MachineName})",
                device_type = "CONTROLLER",
                role = "OPERATOR",
                channel_code = _settings.PlaylistChannelCode,
                status = "ONLINE",
                telemetry = new
                {
                    operator_user = Environment.UserName,
                    engine_host = _settings.EngineHost,
                    engine_connected = engineConnected
                }
            };
            using var _ = await _http.PostAsJsonAsync("api/v1/devices/heartbeat", payload);
        }
        catch { }
    }

    public async Task<OrchestratorSyncResult> SyncPlaylistAsync(DailyManifestLoadResult manifest)
    {
        var res = new OrchestratorSyncResult();
        if (!IsConfigured)
        {
            res.Error = "CONTROLLER_API_KEY ayarlı değil.";
            return res;
        }
        try
        {
            var payload = new
            {
                broadcast_date = manifest.BroadcastDate,
                channel_code = manifest.ChannelCode,
                channel_name = manifest.ChannelName,
                list_code = manifest.ListCode,
                source_dir = manifest.SourceDir,
                manifest_file_name = manifest.ManifestFileName,
                manifest_sha256 = manifest.ManifestSha256,
                published_by = manifest.PublishedBy,
                items = manifest.Items.Select(i => new
                {
                    order_no = i.OrderNo,
                    start_time = i.StartTime,
                    end_time = i.EndTime,
                    duration_sec = i.DurationSec,
                    row_type = i.RowType,
                    title = i.Title,
                    program_title = i.ProgramTitle,
                    category = i.Category,
                    lpl_file_id = i.LplFileId,
                    logo_name = i.LogoName,
                    mam_file_id = i.MamFileId,
                    physical_file_name = i.PhysicalFileName,
                    smb_highres_path = i.SmbHighResPath,
                    expected_size_bytes = i.ExpectedSizeBytes,
                    codec = i.Codec,
                    resolution = i.Resolution,
                    file_status = i.Status == "HAZIR" ? "READY" : (i.Status == "EKSİK" ? "MISSING" : "UNKNOWN")
                }).ToList()
            };

            using var resp = await _http.PostAsJsonAsync("api/v1/playlists/sync", payload);
            string raw = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                res.Error = $"Sync HTTP {(int)resp.StatusCode}: {raw}";
                return res;
            }

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            res.Ok = true;
            res.Changed = root.TryGetProperty("changed", out var cEl) && cEl.GetBoolean();
            if (root.TryGetProperty("playlist", out var plEl))
            {
                if (plEl.TryGetProperty("id", out var idEl)) res.PlaylistId = idEl.GetInt64();
                if (plEl.TryGetProperty("version_no", out var vEl)) res.VersionNo = vEl.GetInt32();
            }
            if (root.TryGetProperty("diff", out var diffEl))
            {
                if (diffEl.TryGetProperty("added_files", out var af) && af.ValueKind == JsonValueKind.Array)
                    res.AddedFiles = af.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s != "").ToList();
                if (diffEl.TryGetProperty("removed_files", out var rf) && rf.ValueKind == JsonValueKind.Array)
                    res.RemovedFiles = rf.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s != "").ToList();
            }
        }
        catch (Exception ex)
        {
            res.Error = ex.Message;
        }
        return res;
    }

    public async Task<(bool Ok, string Message, List<OrchestratorTransferJobDto> Jobs)> EnqueueTransfersAsync(
        long? playlistId,
        string broadcastDate,
        string channelCode,
        IEnumerable<DailySyncRow> rows,
        bool force = false)
    {
        if (!IsConfigured)
            return (false, "CONTROLLER_API_KEY ayarlı değil.", new());

        // Deduplicate by TargetFileName, keeping earliest broadcast StartTime as priority!
        var unique = new Dictionary<string, DailySyncRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.LplFileId)) continue;
            string key = r.TargetFileName;
            if (!unique.TryGetValue(key, out var cur) ||
                string.CompareOrdinal(
                    string.IsNullOrWhiteSpace(r.StartTime) ? "23:59:59" : r.StartTime,
                    string.IsNullOrWhiteSpace(cur.StartTime) ? "23:59:59" : cur.StartTime) < 0)
            {
                unique[key] = r;
            }
        }

        if (unique.Count == 0)
            return (true, "Aktarılacak dosya yok.", new());

        try
        {
            var payload = new
            {
                playlist_id = playlistId,
                broadcast_date = broadcastDate,
                channel_code = channelCode,
                files = unique.Values.Select(r => new
                {
                    lpl_file_id = r.LplFileId,
                    target_file_name = r.TargetFileName,
                    mam_file_id = r.MamFileId,
                    source_path_hint = r.SmbHighResPath,
                    priority_air_time = string.IsNullOrWhiteSpace(r.StartTime) ? "23:59:59" : r.StartTime,
                    expected_size_bytes = r.ExpectedSizeBytes,
                    force
                }).ToList()
            };

            using var resp = await _http.PostAsJsonAsync("api/v1/transfers/enqueue", payload);
            string raw = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return (false, $"Transfer kuyruğa alma hatası (HTTP {(int)resp.StatusCode}): {raw}", new());

            using var doc = JsonDocument.Parse(raw);
            var jobs = new List<OrchestratorTransferJobDto>();
            if (doc.RootElement.TryGetProperty("jobs", out var jEl))
            {
                jobs = JsonSerializer.Deserialize<List<OrchestratorTransferJobDto>>(jEl.GetRawText()) ?? new();
            }
            return (true, $"{unique.Count} tekil klip 202 transfer kuyruğuna gönderildi.", jobs);
        }
        catch (Exception ex)
        {
            return (false, $"Transfer kuyruğa alma hatası: {ex.Message}", new());
        }
    }

    public async Task<List<OrchestratorTransferJobDto>> GetTransfersAsync(string broadcastDate, string channelCode)
    {
        if (!IsConfigured) return new();
        try
        {
            using var resp = await _http.GetAsync(
                $"api/v1/transfers?broadcast_date={Uri.EscapeDataString(broadcastDate)}&channel_code={Uri.EscapeDataString(channelCode)}&limit=500");
            if (!resp.IsSuccessStatusCode) return new();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("jobs", out var jEl))
            {
                return JsonSerializer.Deserialize<List<OrchestratorTransferJobDto>>(jEl.GetRawText()) ?? new();
            }
        }
        catch { }
        return new();
    }

    public async Task<List<OrchestratorTransferJobDto>> GetRecentTransfersAsync(string? channelCode, int limit = 150)
    {
        if (!IsConfigured) return new();
        try
        {
            string url = string.IsNullOrWhiteSpace(channelCode)
                ? $"api/v1/transfers?limit={limit}"
                : $"api/v1/transfers?channel_code={Uri.EscapeDataString(channelCode)}&limit={limit}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return new();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("jobs", out var jEl))
            {
                return JsonSerializer.Deserialize<List<OrchestratorTransferJobDto>>(jEl.GetRawText()) ?? new();
            }
        }
        catch { }
        return new();
    }

    public async Task<(bool Ok, string Message)> RetryTransferAsync(long jobId)
    {
        try
        {
            using var resp = await _http.PostAsync($"api/v1/transfers/{jobId}/retry", null);
            return resp.IsSuccessStatusCode
                ? (true, $"İş #{jobId} yeniden kuyruğa alındı.")
                : (false, $"Retry HTTP {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public async Task<(bool Ok, string Message)> CancelTransferAsync(long jobId)
    {
        try
        {
            using var resp = await _http.PostAsync($"api/v1/transfers/{jobId}/cancel", null);
            return resp.IsSuccessStatusCode
                ? (true, $"İş #{jobId} durduruldu / iptal edildi (TRF-402).")
                : (false, $"İptal HTTP {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public async Task<(bool Ok, int Deleted, string Message)> ClearFinishedTransfersAsync(string channelCode, bool includeErrors = true)
    {
        if (!IsConfigured) return (false, 0, "Orchestrator API anahtarı ayarlı değil.");
        try
        {
            string url = $"api/v1/transfers/clear?channel_code={Uri.EscapeDataString(channelCode)}&include_errors={(includeErrors ? "true" : "false")}";
            using var resp = await _http.PostAsync(url, null);
            string body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return (false, 0, $"HTTP {(int)resp.StatusCode}: {body}");

            using var doc = JsonDocument.Parse(body);
            int del = doc.RootElement.TryGetProperty("deleted", out var dEl) ? dEl.GetInt32() : 0;
            return (true, del, $"🧹 {del} adet tamamlanmış/iptal/hatalı transfer kaydı temizlendi (aktif işler korundu).");
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    public async Task<List<OrchestratorAuditLogDto>> GetTransferAuditLogsAsync(int limit = 120)
    {
        if (!IsConfigured) return new();
        try
        {
            using var resp = await _http.GetAsync($"api/v1/audit?category=TRANSFER&limit={limit}");
            if (!resp.IsSuccessStatusCode) return new();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("logs", out var lEl))
            {
                return JsonSerializer.Deserialize<List<OrchestratorAuditLogDto>>(lEl.GetRawText()) ?? new();
            }
        }
        catch { }
        return new();
    }

    public async Task PostSystemEventAsync(string severity, string component, string eventType, string message, object? details = null)
    {
        if (!IsConfigured) return;
        try
        {
            var payload = new
            {
                broadcast_date = DateTime.Today.ToString("yyyy-MM-dd"),
                device_id = _settings.ControllerDeviceId,
                component,
                severity,
                event_type = eventType,
                actor_user = Environment.UserName,
                message,
                details_json = details ?? new { }
            };
            using var _ = await _http.PostAsJsonAsync("api/v1/system-events", payload);
        }
        catch { }
    }

    public async Task RegisterRolloverBoundaryAsync(string channelCode, string broadcastDate, string listLabel, string firstItemId, int itemCount)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(firstItemId)) return;
        try
        {
            var payload = new
            {
                channel_code = string.IsNullOrWhiteSpace(channelCode) ? _settings.PlaylistChannelCode : channelCode,
                broadcast_date = broadcastDate,
                list_label = listLabel,
                first_item_id = firstItemId,
                item_count = itemCount
            };
            using var _ = await _http.PostAsJsonAsync("api/v1/playlists/rollover-boundary", payload);
        }
        catch { }
    }

    public void Dispose() => _http.Dispose();
}
