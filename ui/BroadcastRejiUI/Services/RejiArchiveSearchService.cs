using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows.Media;
using Microsoft.Data.SqlClient;

namespace BroadcastRejiUI.Services;

public sealed class SearchResultItem
{
    public string FileName { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string SourceKind { get; set; } = "LOCAL"; // LOCAL | MAM | ARCHIVE
    public string SourceBadge { get; set; } = "🎬 Reji";
    public long DurationFrames { get; set; }
    public string DurationTc { get; set; } = "00:00:00:00";
    public string Category { get; set; } = "";
    public bool IsLocalReady => SourceKind == "LOCAL";

    public Brush SourceBrush => SourceKind switch
    {
        "LOCAL" => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        "ARCHIVE" => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        _ => new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))
    };
}

public sealed class RejiArchiveSearchService
{
    private static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mxf", ".mp4", ".mov", ".mpg", ".mpeg", ".ts", ".mkv", ".avi"
    };

    public string LastSearchDiagnostics { get; private set; } = "";

    public static string RewriteNasPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        string p = rawPath.Trim();
        p = p.Replace(@"\\10.34.203.254\", @"\\172.30.6.70\", StringComparison.OrdinalIgnoreCase);
        p = p.Replace(@"\\192.168.3.70\", @"\\172.30.6.70\", StringComparison.OrdinalIgnoreCase);
        return p;
    }

    private static string NormalizeTr(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace('İ', 'i').Replace('I', 'i').Replace('ı', 'i')
                .Replace('Ğ', 'g').Replace('ğ', 'g')
                .Replace('Ü', 'u').Replace('ü', 'u')
                .Replace('Ş', 's').Replace('ş', 's')
                .Replace('Ö', 'o').Replace('ö', 'o')
                .Replace('Ç', 'c').Replace('ç', 'c')
                .ToLowerInvariant();
    }

    private static int ScoreResult(SearchResultItem item, string normQuery, string[] normTokens)
    {
        string nt = NormalizeTr(item.DisplayTitle);
        string nf = NormalizeTr(item.FileName);
        int score = 100;
        if (nt == normQuery || nf == normQuery) score = 0;
        else if (nt.StartsWith(normQuery, StringComparison.Ordinal)) score = 10;
        else if (nt.Contains(normQuery, StringComparison.Ordinal)) score = 20;
        else if (nf.StartsWith(normQuery, StringComparison.Ordinal)) score = 30;
        else if (normTokens.All(t => nt.Contains(t, StringComparison.Ordinal))) score = 40;
        else if (normTokens.All(t => nf.Contains(t, StringComparison.Ordinal))) score = 50;
        else score = 70;

        // Slight boost for clips already ready on 206 D:\Clips4
        if (item.IsLocalReady) score -= 5;
        return score;
    }

    public async Task<List<SearchResultItem>> SearchAllAsync(
        string query,
        string scope, // ALL | LOCAL | MAM | ARCHIVE
        IReadOnlyList<SearchResultItem> localClips,
        RejiSettings settings,
        CancellationToken ct)
    {
        string q = (query ?? "").Trim();
        string normQ = NormalizeTr(q);
        string[] normTokens = normQ.Split(new[] { ' ', '\t', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        var merged = new List<SearchResultItem>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var diagParts = new List<string>();

        // 1) Local Reji clips (D:\Clips4) with Turkish-insensitive multi-word match
        if (scope is "ALL" or "LOCAL")
        {
            int localHits = 0;
            foreach (var c in localClips)
            {
                string hay = NormalizeTr(c.DisplayTitle + " " + c.FileName);
                if (normTokens.Length == 0 || normTokens.All(t => hay.Contains(t, StringComparison.Ordinal)))
                {
                    merged.Add(c);
                    seenFiles.Add(c.FileName);
                    localHits++;
                }
            }
            diagParts.Add($"Reji:{localHits}");
        }

        if (string.IsNullOrWhiteSpace(q))
        {
            LastSearchDiagnostics = string.Join(" | ", diagParts);
            return merged;
        }

        // 2) Fast parallel search: MAM SQL (indexes both tv_mam & tv_yayin_arsiv!) + fast SMB wildcard scan (4s budget)
        Task<(List<SearchResultItem> Items, string Diag)>? mamTask = null;
        Task<(List<SearchResultItem> Items, string Diag)>? archiveFsTask = null;
        Task<(List<SearchResultItem> Items, string Diag)>? mamFsTask = null;

        if (scope is "ALL" or "MAM" or "ARCHIVE")
            mamTask = SearchMamSqlAsync(q, scope, settings, ct);
        if (scope is "ALL" or "ARCHIVE")
            archiveFsTask = SearchUncFastAsync(q, settings.ArchiveShareRoot, "ARCHIVE", "📂 Arşiv", 60, TimeSpan.FromSeconds(4), ct);
        if (scope is "ALL" or "MAM")
            mamFsTask = SearchUncFastAsync(q, Path.Combine(settings.MamShareRoot, "HighRes"), "MAM", "🗄 MAM", 60, TimeSpan.FromSeconds(4), ct);

        if (mamTask != null)
        {
            var (items, diag) = await mamTask;
            diagParts.Add(diag);
            foreach (var it in items)
                if (seenFiles.Add(it.FileName)) merged.Add(it);
        }
        if (archiveFsTask != null)
        {
            var (items, diag) = await archiveFsTask;
            diagParts.Add(diag);
            foreach (var it in items)
                if (seenFiles.Add(it.FileName)) merged.Add(it);
        }
        if (mamFsTask != null)
        {
            var (items, diag) = await mamFsTask;
            diagParts.Add(diag);
            foreach (var it in items)
                if (seenFiles.Add(it.FileName)) merged.Add(it);
        }

        // 3) Rank results by relevance (exact -> startsWith -> phrase -> all-words -> local ready boost)
        merged = merged
            .OrderBy(x => ScoreResult(x, normQ, normTokens))
            .ThenBy(x => x.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        LastSearchDiagnostics = string.Join(" | ", diagParts);
        return merged;
    }

    private async Task<(List<SearchResultItem> Items, string Diag)> SearchMamSqlAsync(
        string query, string scope, RejiSettings s, CancellationToken ct)
    {
        var results = new List<SearchResultItem>();
        try
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = s.MamServer,
                InitialCatalog = s.MamDatabase,
                UserID = s.MamUser,
                Password = s.MamPassword,
                Encrypt = false,
                TrustServerCertificate = true,
                ConnectTimeout = 4
            };
            await using var conn = new SqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 8;

            var tokens = query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string where = "WHERE ISNULL(f.deleted,0)=0 AND ISNULL(f.isDirectory,0)=0";
            for (int i = 0; i < tokens.Length; i++)
            {
                string p = $"@t{i}";
                where += $" AND (f.name LIKE {p} OR f.fileName LIKE {p})";
                cmd.Parameters.AddWithValue(p, "%" + tokens[i] + "%");
            }
            cmd.Parameters.AddWithValue("@exactQ", query);
            cmd.Parameters.AddWithValue("@prefixQ", query + "%");
            cmd.Parameters.AddWithValue("@phraseQ", "%" + query + "%");

            cmd.CommandText = $@"
SELECT TOP 150
    ISNULL(f.name, '') AS clipName,
    ISNULL(f.fileName, '') AS fileName,
    ISNULL(f.duration, 0) AS durationMs,
    ISNULL(c.categoryName, '') AS categoryName,
    (SELECT TOP 1 fl.filePath FROM dbo.FileLocations fl
     WHERE fl.fileId=f.fileId
       AND ISNULL(fl.deleted,0)=0
       AND ISNULL(fl.filePath,'') NOT LIKE '%LowRes%'
       AND ISNULL(fl.filePath,'') NOT LIKE '%Proxy%'
       AND ISNULL(fl.filePath,'') NOT LIKE '%Thumb%'
     ORDER BY CASE
                WHEN fl.filePath LIKE '%HighRes%' THEN 0
                WHEN fl.filePath LIKE '%tv_yayin_arsiv%' THEN 1
                WHEN fl.isMain=1 THEN 2
                ELSE 3
              END, fl.id DESC) AS bestPath
FROM dbo.Files f
LEFT JOIN dbo.Categories c ON c.categoryId = f.categoryId
{where}
ORDER BY
    CASE
        WHEN f.name = @exactQ THEN 0
        WHEN f.name LIKE @prefixQ THEN 1
        WHEN f.name LIKE @phraseQ THEN 2
        WHEN f.fileName LIKE @prefixQ THEN 3
        ELSE 4
    END,
    f.fileId DESC";

            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                string clipName = r.GetString(0);
                string fileName = r.GetString(1);
                long durMs = Convert.ToInt64(r.GetValue(2));
                string cat = r.GetString(3);
                string rawPath = r.IsDBNull(4) ? "" : r.GetString(4);
                string path = RewriteNasPath(rawPath);

                // Never return LowRes / Proxy files to broadcast Reji playout!
                if (path.Contains("LowRes", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("Proxy", StringComparison.OrdinalIgnoreCase))
                    continue;

                string fn = !string.IsNullOrEmpty(path)
                    ? Path.GetFileName(path)
                    : (!string.IsNullOrEmpty(fileName) ? fileName : clipName + ".mxf");
                if (string.IsNullOrEmpty(path))
                    path = Path.Combine(s.MamShareRoot, "HighRes", fn);

                bool isArchive = path.Contains("tv_yayin_arsiv", StringComparison.OrdinalIgnoreCase);
                if (scope == "ARCHIVE" && !isArchive) continue;
                if (scope == "MAM" && isArchive) continue;

                long frames = Math.Max(0, (durMs * 25) / 1000);

                results.Add(new SearchResultItem
                {
                    FileName = fn,
                    DisplayTitle = string.IsNullOrWhiteSpace(clipName) ? Path.GetFileNameWithoutExtension(fn) : clipName,
                    FullPath = path,
                    SourceKind = isArchive ? "ARCHIVE" : "MAM",
                    SourceBadge = isArchive ? "📂 Arşiv" : "🗄 MAM",
                    DurationFrames = frames,
                    DurationTc = TrimDialog.FramesToTc(frames),
                    Category = cat
                });
            }
            return (results, $"MAM-SQL:{results.Count}");
        }
        catch (Exception ex)
        {
            return (results, $"MAM-SQL HATA:{ex.Message}");
        }
    }

    /// <summary>
    /// Fast server-side SMB wildcard search with strict time budget (never hangs UI on huge NAS trees!).
    /// Searches root + matching top-level subfolders + known HighRes category folders.
    /// </summary>
    private static Task<(List<SearchResultItem> Items, string Diag)> SearchUncFastAsync(
        string query, string rootDir, string kind, string badge, int maxResults, TimeSpan budget, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var list = new List<SearchResultItem>();
            if (string.IsNullOrWhiteSpace(rootDir)) return (list, $"{kind}:yol-yok");
            try
            {
                if (!Directory.Exists(rootDir)) return (list, $"{kind}:erişim-yok");
                var sw = Stopwatch.StartNew();
                var tokens = query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0) return (list, $"{kind}:0");
                string pattern = "*" + tokens[0] + "*";

                void ScanDir(string dir, bool recursive)
                {
                    if (ct.IsCancellationRequested || sw.Elapsed > budget || list.Count >= maxResults) return;
                    try
                    {
                        var opts = new EnumerationOptions
                        {
                            IgnoreInaccessible = true,
                            RecurseSubdirectories = recursive,
                            MaxRecursionDepth = recursive ? 2 : 0
                        };
                        foreach (string file in Directory.EnumerateFiles(dir, pattern, opts))
                        {
                            if (ct.IsCancellationRequested || sw.Elapsed > budget || list.Count >= maxResults) break;
                            if (file.Contains("LowRes", StringComparison.OrdinalIgnoreCase) ||
                                file.Contains("Proxy", StringComparison.OrdinalIgnoreCase) ||
                                file.Contains("Thumb", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!MediaExts.Contains(Path.GetExtension(file))) continue;
                            string fn = Path.GetFileName(file);
                            bool allMatch = true;
                            for (int i = 1; i < tokens.Length; i++)
                            {
                                if (!fn.Contains(tokens[i], StringComparison.OrdinalIgnoreCase)) { allMatch = false; break; }
                            }
                            if (!allMatch) continue;
                            list.Add(new SearchResultItem
                            {
                                FileName = fn,
                                DisplayTitle = Path.GetFileNameWithoutExtension(fn),
                                FullPath = file,
                                SourceKind = kind,
                                SourceBadge = badge,
                                DurationFrames = 0,
                                DurationTc = "--:--:--:--"
                            });
                        }
                    }
                    catch { }
                }

                // 1) Root files
                ScanDir(rootDir, recursive: false);

                // 2) Top-level subfolders: skip LowRes/Proxy/Thumb folders completely!
                var subDirs = Directory.GetDirectories(rootDir)
                    .Where(d =>
                    {
                        string dn = Path.GetFileName(d);
                        return !dn.Contains("LowRes", StringComparison.OrdinalIgnoreCase) &&
                               !dn.Contains("Proxy", StringComparison.OrdinalIgnoreCase) &&
                               !dn.Contains("Thumb", StringComparison.OrdinalIgnoreCase);
                    }).ToArray();
                var matchingDirs = subDirs.Where(d =>
                    tokens.Any(t => Path.GetFileName(d).Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
                foreach (string d in matchingDirs)
                    ScanDir(d, recursive: true);

                // For HighRes (~11 category folders), scan all of them fast with SMB wildcard pattern
                if (subDirs.Length <= 25)
                {
                    foreach (string d in subDirs)
                    {
                        if (!matchingDirs.Contains(d))
                            ScanDir(d, recursive: false);
                    }
                }

                return (list, $"{badge}:{list.Count}");
            }
            catch (Exception ex)
            {
                return (list, $"{kind} HATA:{ex.Message}");
            }
        }, ct);
    }

    public static string? ResolveExistingSourcePath(SearchResultItem item, RejiSettings s)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.FullPath))
            candidates.Add(RewriteNasPath(item.FullPath));
        if (!string.IsNullOrWhiteSpace(item.FileName))
        {
            candidates.Add(Path.Combine(s.MamShareRoot, "HighRes", item.FileName));
            candidates.Add(Path.Combine(s.ArchiveShareRoot, item.FileName));
        }

        foreach (string c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    public static async Task<(bool Ok, string Message)> CancelTransferJobAsync(long jobId, RejiSettings settings)
    {
        if (jobId <= 0 || string.IsNullOrWhiteSpace(settings.OrchestratorProxyUrl) || string.IsNullOrWhiteSpace(settings.OrchestratorApiKey))
            return (false, "202 Proxy/API anahtarı ayarlı değil.");
        try
        {
            using var http = new HttpClient
            {
                BaseAddress = new Uri(settings.OrchestratorProxyUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(8)
            };
            http.DefaultRequestHeaders.Add("X-API-Key", settings.OrchestratorApiKey.Trim());
            using var resp = await http.PostAsync($"api/v1/transfers/{jobId}/cancel", null);
            return resp.IsSuccessStatusCode
                ? (true, $"Transfer #{jobId} iptal edildi.")
                : (false, $"İptal hatası (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync()}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public static async Task<(bool Ok, string Message)> RetryTransferJobAsync(long jobId, RejiSettings settings)
    {
        if (jobId <= 0 || string.IsNullOrWhiteSpace(settings.OrchestratorProxyUrl) || string.IsNullOrWhiteSpace(settings.OrchestratorApiKey))
            return (false, "202 Proxy/API anahtarı ayarlı değil.");
        try
        {
            using var http = new HttpClient
            {
                BaseAddress = new Uri(settings.OrchestratorProxyUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(8)
            };
            http.DefaultRequestHeaders.Add("X-API-Key", settings.OrchestratorApiKey.Trim());
            using var resp = await http.PostAsync($"api/v1/transfers/{jobId}/retry", null);
            return resp.IsSuccessStatusCode
                ? (true, $"Transfer #{jobId} tekrar kuyruğa alındı.")
                : (false, $"Tekrar hatası (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync()}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public static async Task<(bool Ok, string EngineLocalPath, string Error)> FetchVia202TransferServiceAsync(
        SearchResultItem item,
        string engineClipsDir,
        RejiSettings settings,
        IProgress<(int Percent, double SpeedMBps, string Status)> progress,
        CancellationToken ct,
        Action<long>? onJobCreated = null)
    {
        if (string.IsNullOrWhiteSpace(settings.OrchestratorProxyUrl))
            return (false, "", "202 Proxy URL (http://192.168.3.202:8091) ayarlı değil.");
        if (string.IsNullOrWhiteSpace(settings.OrchestratorApiKey))
            return (false, "", "202/Orchestrator API Anahtarı (X-API-Key) ayarlı değil. ⚙ Engine / SDI Ayarı penceresinden girin.");

        string fileName = Path.GetFileName(item.FileName);
        string lplId = Path.GetFileNameWithoutExtension(fileName);
        string bdate = DateTime.Now.ToString("yyyy-MM-dd");
        string enginePath = Path.Combine(engineClipsDir, fileName);

        using var http = new HttpClient
        {
            BaseAddress = new Uri(settings.OrchestratorProxyUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        http.DefaultRequestHeaders.Add("X-API-Key", settings.OrchestratorApiKey.Trim());

        progress.Report((2, 0, $"202 Transfer kuyruğuna gönderiliyor: {fileName}..."));

        var enqueuePayload = new
        {
            playlist_id = (long?)null,
            broadcast_date = bdate,
            channel_code = settings.RejiChannelCode,
            files = new[]
            {
                new
                {
                    lpl_file_id = lplId,
                    target_file_name = fileName,
                    mam_file_id = (int?)null,
                    source_path_hint = RewriteNasPath(item.FullPath),
                    priority_air_time = "00:00:00",
                    expected_size_bytes = 0L,
                    force = false
                }
            }
        };

        long jobId = 0;
        try
        {
            using var resp = await http.PostAsJsonAsync("api/v1/transfers/enqueue", enqueuePayload, ct);
            string raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, "", $"202 Transfer kuyruğa alınamadı (HTTP {(int)resp.StatusCode}): {raw}");

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array && jobs.GetArrayLength() > 0)
            {
                var first = jobs[0];
                if (first.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out long jid))
                {
                    jobId = jid;
                    onJobCreated?.Invoke(jid);
                }
            }
        }
        catch (Exception ex)
        {
            return (false, "", $"202 Proxy bağlantı hatası: {ex.Message}");
        }

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct);
            try
            {
                using var resp = await http.GetAsync(
                    $"api/v1/transfers?broadcast_date={Uri.EscapeDataString(bdate)}&channel_code={Uri.EscapeDataString(settings.RejiChannelCode)}", ct);
                if (!resp.IsSuccessStatusCode) continue;

                string raw = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
                    continue;

                JsonElement? match = null;
                foreach (var j in jobs.EnumerateArray())
                {
                    if (jobId > 0 && j.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out long id) && id == jobId)
                    {
                        match = j;
                        break;
                    }
                    if (j.TryGetProperty("target_file_name", out var fnEl) &&
                        string.Equals(fnEl.GetString(), fileName, StringComparison.OrdinalIgnoreCase))
                    {
                        match = j;
                    }
                }

                if (match == null) continue;
                var m = match.Value;
                string st = m.TryGetProperty("status", out var sEl) ? (sEl.GetString() ?? "") : "";
                double pct = m.TryGetProperty("progress_pct", out var pEl) && pEl.TryGetDouble(out double pv) ? pv : 0;
                double mbps = m.TryGetProperty("speed_mbps", out var spEl) && spEl.TryGetDouble(out double sv) ? sv : 0;
                string err = m.TryGetProperty("error_message", out var eEl) ? (eEl.GetString() ?? "") : "";

                if (st == "COMPLETED")
                {
                    progress.Report((100, mbps, $"202 Transfer tamamlandı: {fileName}"));
                    return (true, enginePath, "");
                }
                if (st is "FAILED" or "CANCELLED")
                {
                    return (false, "", $"202 Transfer başarısız ({st}): {err}");
                }

                progress.Report(((int)Math.Clamp(pct, 2, 99), mbps, $"202 Aktarıyor ({st}): {fileName} — %{pct:F0} ({mbps:F1} MB/s)"));
            }
            catch (OperationCanceledException)
            {
                return (false, "", "202 transfer takibi iptal edildi (arka planda 202 devam edebilir).");
            }
            catch { }
        }

        return (false, "", "İptal edildi.");
    }

    public static async Task<(bool Ok, string EngineLocalPath, string Error)> FetchToRejiClipsAsync(
        SearchResultItem item,
        string engineClipsDir,
        RejiSettings settings,
        IProgress<(int Percent, double SpeedMBps, string Status)> progress,
        CancellationToken ct)
    {
        string? srcPath = await Task.Run(() => ResolveExistingSourcePath(item, settings), ct);
        if (string.IsNullOrEmpty(srcPath))
            return (false, "", $"Kaynak dosya bulunamadı: {item.FullPath}");

        string targetDir = !string.IsNullOrWhiteSpace(settings.RejiTargetShareUnc)
            ? settings.RejiTargetShareUnc
            : engineClipsDir;

        if (!string.IsNullOrWhiteSpace(engineClipsDir) && Directory.Exists(engineClipsDir))
            targetDir = engineClipsDir;

        if (!Directory.Exists(targetDir))
        {
            return (false, "", $"Reji hedef klasörüne erişilemiyor: {targetDir}");
        }

        string fileName = Path.GetFileName(srcPath);
        string destFinal = Path.Combine(targetDir, fileName);
        string enginePath = Path.Combine(engineClipsDir, fileName);

        if (File.Exists(destFinal))
        {
            progress.Report((100, 0, $"Zaten mevcut: {fileName}"));
            return (true, enginePath, "");
        }

        string destPart = destFinal + ".reji_part";
        try
        {
            long totalBytes = new FileInfo(srcPath).Length;
            long copied = 0;
            byte[] buf = new byte[4 * 1024 * 1024];
            var sw = Stopwatch.StartNew();

            await using (var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, buf.Length, true))
            await using (var dst = new FileStream(destPart, FileMode.Create, FileAccess.Write, FileShare.None, buf.Length, true))
            {
                int read;
                while ((read = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct);
                    copied += read;
                    int pct = totalBytes > 0 ? (int)Math.Clamp(copied * 100 / totalBytes, 0, 99) : 0;
                    double mbps = sw.Elapsed.TotalSeconds > 0.1 ? (copied / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0;
                    progress.Report((pct, mbps, $"{fileName} getiriliyor... %{pct} ({mbps:F1} MB/s)"));
                }
            }

            if (File.Exists(destFinal)) File.Delete(destFinal);
            File.Move(destPart, destFinal);
            progress.Report((100, 0, $"Tamamlandı: {fileName}"));
            return (true, enginePath, "");
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(destPart)) File.Delete(destPart); } catch { }
            return (false, "", "Aktarım iptal edildi.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(destPart)) File.Delete(destPart); } catch { }
            return (false, "", $"Kopyalama hatası: {ex.Message}");
        }
    }
}
