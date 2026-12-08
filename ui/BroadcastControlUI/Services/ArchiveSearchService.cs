using System.Globalization;
using System.IO;
using BroadcastControlUI.Models;

namespace BroadcastControlUI.Services;

/// <summary>
/// Indexes and searches the broadcast archive SMB share (e.g. \\172.30.6.70\tv_yayin_arsiv)
/// asynchronously in memory so live typing never blocks the Controller UI or impacts playout.
/// </summary>
public sealed class ArchiveSearchService
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mxf", ".mp4", ".mov", ".mpg", ".mpeg", ".ts", ".m2t", ".avi", ".mkv"
    };

    private readonly object _lock = new();
    private List<ArchiveMediaItemDto> _cache = new();
    private DateTime _lastIndexedUtc = DateTime.MinValue;
    private string _indexedRoot = "";
    private bool _indexing;

    public bool IsIndexing => _indexing;
    public int CachedCount { get { lock (_lock) return _cache.Count; } }
    public DateTime LastIndexedLocal => _lastIndexedUtc == DateTime.MinValue ? DateTime.MinValue : _lastIndexedUtc.ToLocalTime();

    public async Task<(bool Ok, string Message, int Count)> EnsureIndexedAsync(
        string archiveRoot,
        string smbUser,
        string smbPassword,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        string root = (archiveRoot ?? "").Trim().TrimEnd('\\');
        if (string.IsNullOrEmpty(root))
            return (false, "Yayın arşivi adresi tanımlı değil.", 0);

        lock (_lock)
        {
            if (!forceRefresh && _cache.Count > 0 &&
                string.Equals(_indexedRoot, root, StringComparison.OrdinalIgnoreCase) &&
                (DateTime.UtcNow - _lastIndexedUtc) < TimeSpan.FromMinutes(15))
            {
                return (true, $"Arşiv önbellekten hazır ({_cache.Count:N0} dosya)", _cache.Count);
            }
        }

        _indexing = true;
        try
        {
            return await Task.Run(() =>
            {
                var (connOk, connMsg) = NetworkShareHelper.EnsureShareConnected(root, smbUser, smbPassword);
                if (!connOk && !Directory.Exists(root))
                    return (false, $"Arşiv paylaşımına erişilemedi ({root}): {connMsg}", 0);

                var found = new List<ArchiveMediaItemDto>(4096);
                var opts = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                };

                foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*", opts))
                {
                    if (ct.IsCancellationRequested) break;
                    if (!MediaExtensions.Contains(fi.Extension)) continue;

                    string full = fi.FullName;
                    string relDir = "";
                    if (fi.DirectoryName != null && fi.DirectoryName.Length > root.Length)
                        relDir = fi.DirectoryName.Substring(root.Length).TrimStart('\\');

                    found.Add(new ArchiveMediaItemDto
                    {
                        FileName = fi.Name,
                        RelativeFolder = relDir,
                        FullPath = full,
                        FileSizeBytes = fi.Length,
                        LastModified = fi.LastWriteTime
                    });
                }

                found.Sort((a, b) => b.LastModified.CompareTo(a.LastModified));

                lock (_lock)
                {
                    _cache = found;
                    _indexedRoot = root;
                    _lastIndexedUtc = DateTime.UtcNow;
                }

                return (true, $"Yayın arşivi tarandı ({found.Count:N0} medya dosyası)", found.Count);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return (false, "Tarama iptal edildi.", CachedCount);
        }
        catch (Exception ex)
        {
            return (false, $"Arşiv tarama hatası: {ex.Message}", CachedCount);
        }
        finally
        {
            _indexing = false;
        }
    }

    public List<ArchiveMediaItemDto> SearchCached(string query)
    {
        List<ArchiveMediaItemDto> snapshot;
        lock (_lock) snapshot = _cache;

        string trimmed = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return snapshot;

        var tokens = trimmed
            .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeTurkish)
            .ToArray();

        var matches = new List<ArchiveMediaItemDto>();
        foreach (var item in snapshot)
        {
            string hay = NormalizeTurkish(item.FileName + " " + item.RelativeFolder);
            bool allMatch = true;
            foreach (var tok in tokens)
            {
                if (!hay.Contains(tok, StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch) matches.Add(item);
        }
        return matches;
    }

    public static string NormalizeTurkish(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.ToLower(new CultureInfo("tr-TR"))
            .Replace('ı', 'i')
            .Replace('ğ', 'g')
            .Replace('ü', 'u')
            .Replace('ş', 's')
            .Replace('ö', 'o')
            .Replace('ç', 'c');
    }
}
