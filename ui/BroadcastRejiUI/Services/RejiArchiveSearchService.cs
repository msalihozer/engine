using System.Diagnostics;
using System.IO;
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

    public static string RewriteNasPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        string p = rawPath.Trim();
        p = p.Replace(@"\\10.34.203.254\", @"\\172.30.6.70\", StringComparison.OrdinalIgnoreCase);
        p = p.Replace(@"\\192.168.3.70\", @"\\172.30.6.70\", StringComparison.OrdinalIgnoreCase);
        return p;
    }

    public async Task<List<SearchResultItem>> SearchAllAsync(
        string query,
        string scope, // ALL | LOCAL | MAM | ARCHIVE
        IReadOnlyList<SearchResultItem> localClips,
        RejiSettings settings,
        CancellationToken ct)
    {
        string q = (query ?? "").Trim();
        var merged = new List<SearchResultItem>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) Local Reji clips (D:\Clips4)
        if (scope is "ALL" or "LOCAL")
        {
            foreach (var c in localClips)
            {
                if (string.IsNullOrEmpty(q) ||
                    c.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    merged.Add(c);
                    seenFiles.Add(c.FileName);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(q))
            return merged;

        var tasks = new List<Task<List<SearchResultItem>>>();
        if (scope is "ALL" or "MAM")
            tasks.Add(SearchMamSqlAsync(q, settings, ct));
        if (scope is "ALL" or "ARCHIVE")
            tasks.Add(SearchUncDirectoryAsync(q, settings.ArchiveShareRoot, "ARCHIVE", "📂 Arşiv", 120, ct));
        if (scope is "ALL" or "MAM")
            tasks.Add(SearchUncDirectoryAsync(q, Path.Combine(settings.MamShareRoot, "HighRes"), "MAM", "🗄 MAM", 80, ct));

        var batches = await Task.WhenAll(tasks);
        foreach (var batch in batches)
        {
            foreach (var item in batch)
            {
                if (seenFiles.Add(item.FileName))
                {
                    merged.Add(item);
                }
            }
        }

        return merged;
    }

    private async Task<List<SearchResultItem>> SearchMamSqlAsync(string query, RejiSettings s, CancellationToken ct)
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
            cmd.CommandTimeout = 10;

            var tokens = query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string where = "WHERE ISNULL(f.deleted,0)=0 AND ISNULL(f.isDirectory,0)=0";
            for (int i = 0; i < tokens.Length; i++)
            {
                string p = $"@t{i}";
                where += $" AND (f.name LIKE {p} OR f.fileName LIKE {p} OR ISNULL(f.tags,'') LIKE {p})";
                cmd.Parameters.AddWithValue(p, "%" + tokens[i] + "%");
            }

            cmd.CommandText = $@"
SELECT TOP 150
    ISNULL(f.name, '') AS clipName,
    ISNULL(f.fileName, '') AS fileName,
    ISNULL(f.duration, 0) AS durationMs,
    ISNULL(c.categoryName, '') AS categoryName,
    (SELECT TOP 1 fl.filePath FROM dbo.FileLocations fl
     WHERE fl.fileId=f.fileId AND ISNULL(fl.deleted,0)=0
     ORDER BY CASE WHEN fl.filePath LIKE '%tv_yayin_arsiv%' THEN 0 WHEN fl.isMain=1 THEN 1 ELSE 2 END, fl.id DESC) AS bestPath
FROM dbo.Files f
LEFT JOIN dbo.Categories c ON c.categoryId = f.categoryId
{where}
ORDER BY f.fileId DESC";

            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                string clipName = r.GetString(0);
                string fileName = r.GetString(1);
                long durMs = Convert.ToInt64(r.GetValue(2));
                string cat = r.GetString(3);
                string rawPath = r.IsDBNull(4) ? "" : r.GetString(4);
                string path = RewriteNasPath(rawPath);

                string fn = !string.IsNullOrEmpty(path)
                    ? Path.GetFileName(path)
                    : (!string.IsNullOrEmpty(fileName) ? fileName : clipName + ".mxf");
                if (string.IsNullOrEmpty(path))
                    path = Path.Combine(s.MamShareRoot, "HighRes", fn);

                bool isArchive = path.Contains("tv_yayin_arsiv", StringComparison.OrdinalIgnoreCase);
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
        }
        catch { }
        return results;
    }

    private static Task<List<SearchResultItem>> SearchUncDirectoryAsync(
        string query, string rootDir, string kind, string badge, int maxResults, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var list = new List<SearchResultItem>();
            if (string.IsNullOrWhiteSpace(rootDir)) return list;
            try
            {
                if (!Directory.Exists(rootDir)) return list;
                var tokens = query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 3
                };

                foreach (string file in Directory.EnumerateFiles(rootDir, "*", opts))
                {
                    if (ct.IsCancellationRequested || list.Count >= maxResults) break;
                    string ext = Path.GetExtension(file);
                    if (!MediaExts.Contains(ext)) continue;

                    string fn = Path.GetFileName(file);
                    bool match = true;
                    foreach (string tok in tokens)
                    {
                        if (!fn.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (!match) continue;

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
            return list;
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

        // If running on the Engine PC itself, prefer local D:\Clips4 directly if accessible
        if (!string.IsNullOrWhiteSpace(engineClipsDir) && Directory.Exists(engineClipsDir))
            targetDir = engineClipsDir;

        if (!Directory.Exists(targetDir))
        {
            return (false, "", $"Reji hedef klasörüne erişilemiyor: {targetDir}\n(⚙ Engine / SDI Ayarı penceresinden 'Reji Hedef Paylaşım' yolunu kontrol edin)");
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
