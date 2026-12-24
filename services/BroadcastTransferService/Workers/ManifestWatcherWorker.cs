using System.Security.Cryptography;
using System.Text.Json;
using BroadcastTransferService.Models;
using BroadcastTransferService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Workers;

/// <summary>
/// Watches \\172.30.6.70\tv_it\Yayin_Listeleri\{YYYY-MM-DD}\{Channel}\*_manifest.json
/// for today & tomorrow. Whenever a manifest is published or modified (SHA-256 changes),
/// automatically syncs the new version to the Orchestrator (generating diff audit & live WS alerts).
/// Optionally auto-enqueues missing files if AutoEnqueueMissing=true.
/// </summary>
public sealed class ManifestWatcherWorker : BackgroundService
{
    private readonly LiveConfigStore _cfg;
    private readonly OrchestratorClient _orchestrator;
    private readonly SourcePathResolver _resolver;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<ManifestWatcherWorker> _logger;

    private readonly Dictionary<string, string> _lastHashes = new(StringComparer.OrdinalIgnoreCase);
    private TransferServiceOptions Opt => _cfg.Current;

    public ManifestWatcherWorker(
        LiveConfigStore cfg,
        OrchestratorClient orchestrator,
        SourcePathResolver resolver,
        SmbShareAuthenticator smbAuth,
        FileAuditLogger auditLog,
        ILogger<ManifestWatcherWorker> logger)
    {
        _cfg = cfg;
        _orchestrator = orchestrator;
        _resolver = resolver;
        _smbAuth = smbAuth;
        _auditLog = auditLog;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Opt.ManifestWatch.Enabled)
        {
            _logger.LogInformation("ManifestWatcherWorker disabled by config.");
            return;
        }

        int pollSec = Math.Clamp(Opt.ManifestWatch.PollIntervalSeconds, 15, 600);
        _logger.LogInformation(
            "ManifestWatcherWorker started (root={Root}, interval={Sec}s, autoEnqueue={Auto})",
            Opt.ManifestWatch.RootUnc, pollSec, Opt.ManifestWatch.AutoEnqueueMissing);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dates = new[] { DateTime.Today, DateTime.Today.AddDays(1) };
                foreach (var dt in dates)
                {
                    foreach (var ch in Opt.ManifestWatch.Channels)
                    {
                        await CheckManifestFolderAsync(dt, ch, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("ManifestWatcher scan error: {Msg}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(pollSec), stoppingToken);
        }
    }

    private async Task CheckManifestFolderAsync(DateTime dt, string channelCode, CancellationToken ct)
    {
        _smbAuth.EnsureConnected(Opt.ManifestWatch.RootUnc);
        string folder = Path.Combine(Opt.ManifestWatch.RootUnc, dt.ToString("yyyy-MM-dd"), channelCode);
        if (!Directory.Exists(folder)) return;

        string? manifestPath = Directory.GetFiles(folder, "*_manifest.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (string.IsNullOrEmpty(manifestPath)) return;

        byte[] raw = await File.ReadAllBytesAsync(manifestPath, ct);
        string sha256 = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        string cacheKey = $"{dt:yyyy-MM-dd}|{channelCode}|{Path.GetFileName(manifestPath)}";

        if (_lastHashes.TryGetValue(cacheKey, out string? prev) && prev == sha256)
            return;

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        string broadcastDate = dt.ToString("yyyy-MM-dd");
        string channelName = channelCode;
        string listCode = "A";
        string publishedBy = "";

        if (root.TryGetProperty("broadcast", out var bc))
        {
            string? d = GetStr(bc, "date");
            if (!string.IsNullOrWhiteSpace(d)) broadcastDate = d;
            string? cn = GetStr(bc, "channelName");
            if (!string.IsNullOrWhiteSpace(cn)) channelName = cn;
            string? lc = GetStr(bc, "listCode");
            if (!string.IsNullOrWhiteSpace(lc)) listCode = lc;
            publishedBy = GetStr(bc, "publishedBy") ?? "";
        }

        var itemsPayload = new List<object>();
        var uniqueFilesForEnqueue = new Dictionary<string, (int? MamId, string Hint, string AirTime, long ExpectedBytes)>(
            StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            int seq = 0;
            foreach (var it in itemsEl.EnumerateArray())
            {
                seq++;
                int orderNo = GetInt(it, "order", seq);
                string startTime = GetStr(it, "startTime") ?? "";
                string endTime = GetStr(it, "endTime") ?? "";
                int durSec = GetInt(it, "durationSec", 0);
                string rowType = GetStr(it, "rowType") ?? "PROGRAM";
                string title = GetStr(it, "title") ?? "";
                string progTitle = GetStr(it, "programTitle") ?? "";
                string category = GetStr(it, "category") ?? "";
                string lplFileId = GetStr(it, "lplFileId") ?? "";
                string logoName = GetStr(it, "logoName") ?? "";

                int? mamFileId = null;
                string physicalName = "";
                if (it.TryGetProperty("mam", out var mamEl) && mamEl.ValueKind == JsonValueKind.Object)
                {
                    int fid = GetInt(mamEl, "fileId", 0);
                    if (fid > 0) mamFileId = fid;
                    physicalName = GetStr(mamEl, "physicalFileName") ?? "";
                }

                string smbPath = "";
                if (it.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind == JsonValueKind.Object)
                {
                    smbPath = _resolver.ApplyHostRewrites(GetStr(pathsEl, "smbHighResUncPath"));
                }

                long expectedSize = 0;
                string codec = "";
                string resolution = "";
                if (it.TryGetProperty("technical", out var techEl) && techEl.ValueKind == JsonValueKind.Object)
                {
                    expectedSize = GetLong(techEl, "fileSizeBytes", 0);
                    codec = GetStr(techEl, "codec") ?? "";
                    int w = GetInt(techEl, "width", 0);
                    int h = GetInt(techEl, "height", 0);
                    if (w > 0 && h > 0) resolution = $"{w}x{h}";
                }

                if (string.IsNullOrWhiteSpace(lplFileId)) continue;

                itemsPayload.Add(new
                {
                    order_no = orderNo,
                    start_time = startTime,
                    end_time = endTime,
                    duration_sec = durSec,
                    row_type = rowType,
                    title = string.IsNullOrWhiteSpace(title) ? lplFileId : title,
                    program_title = progTitle,
                    category,
                    lpl_file_id = lplFileId,
                    logo_name = logoName,
                    mam_file_id = mamFileId,
                    physical_file_name = physicalName,
                    smb_highres_path = smbPath,
                    expected_size_bytes = expectedSize,
                    codec,
                    resolution,
                    file_status = "UNKNOWN"
                });

                string prio = string.IsNullOrWhiteSpace(startTime) ? "23:59:59" : startTime;
                bool isLiveRow = IsNonTransferableLiveItem(rowType, category, title, lplFileId, physicalName);
                if (!isLiveRow &&
                    (!uniqueFilesForEnqueue.TryGetValue(lplFileId, out var cur) ||
                     string.CompareOrdinal(prio, cur.AirTime) < 0))
                {
                    uniqueFilesForEnqueue[lplFileId] = (mamFileId, smbPath, prio, expectedSize);
                }
            }
        }

        var syncReq = new
        {
            broadcast_date = broadcastDate,
            channel_code = channelCode,
            channel_name = channelName,
            list_code = listCode,
            source_dir = folder,
            manifest_file_name = Path.GetFileName(manifestPath),
            manifest_sha256 = sha256,
            published_by = publishedBy,
            items = itemsPayload
        };

        using var syncResp = await _orchestrator.SyncPlaylistAsync(syncReq, ct);
        _lastHashes[cacheKey] = sha256;

        bool changed = syncResp != null &&
                       syncResp.RootElement.TryGetProperty("changed", out var chEl) &&
                       chEl.ValueKind == JsonValueKind.True;
        long? playlistId = syncResp != null &&
                           syncResp.RootElement.TryGetProperty("playlist", out var plEl) &&
                           plEl.TryGetProperty("id", out var idEl)
            ? idEl.GetInt64()
            : null;

        if (changed)
        {
            _logger.LogInformation(
                "ManifestWatcher synced updated playlist: {Date} {Channel} ({Rows} rows, {Files} unique files)",
                broadcastDate, channelCode, itemsPayload.Count, uniqueFilesForEnqueue.Count);
            _auditLog.Info("ManifestWatch",
                $"SYNCED {broadcastDate} {channelCode} file={Path.GetFileName(manifestPath)} rows={itemsPayload.Count} unique={uniqueFilesForEnqueue.Count}");

            if (Opt.ManifestWatch.AutoEnqueueMissing && uniqueFilesForEnqueue.Count > 0)
            {
                var files = uniqueFilesForEnqueue.Select(kv => new
                {
                    lpl_file_id = kv.Key,
                    mam_file_id = kv.Value.MamId,
                    source_path_hint = kv.Value.Hint,
                    priority_air_time = kv.Value.AirTime,
                    expected_size_bytes = kv.Value.ExpectedBytes
                }).ToList();

                await _orchestrator.EnqueueTransfersAsync(new
                {
                    playlist_id = playlistId,
                    broadcast_date = broadcastDate,
                    channel_code = channelCode,
                    files
                }, ct);
                _auditLog.Info("ManifestWatch", $"Auto-enqueued {files.Count} file(s) for {broadcastDate} {channelCode}");
            }
        }
    }

    private static bool IsNonTransferableLiveItem(string? rowType, string? category, string? title, string? lplId, string? physName)
    {
        string rt = (rowType ?? "").Trim().ToUpperInvariant();
        if (rt is "LIVE" or "LIVE_SDI" or "CANLI" or "LIVE_INPUT" or "ROUTER" or "SWITCH") return true;

        string cat = (category ?? "").Trim().ToUpperInvariant();
        if (cat is "CANLI" or "LIVE" or "CANLI YAYIN") return true;

        foreach (string? raw in new[] { lplId, physName, title })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string up = raw.Trim().ToUpperInvariant();
            if (up is "LIVE" or "CANLI" or "LIVE_SDI" or "LIVE_IN" or "SDI_IN" or "CANLI_YAYIN" ||
                up.StartsWith("LIVE_") || up.StartsWith("LIVE ") || up.StartsWith("CANLI_") || up.StartsWith("CANLI ") ||
                up.Contains("CANLI YAYIN") || up.Contains("CANLI_YAYIN") || up.Contains("LIVE_SDI") ||
                up.Contains("SDI_IN") || up.Contains("SDI IN"))
                return true;
        }
        return false;
    }

    private static string? GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt32(out int n) ? n : fallback;

    private static long GetLong(JsonElement el, string name, long fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt64(out long n) ? n : fallback;
}
