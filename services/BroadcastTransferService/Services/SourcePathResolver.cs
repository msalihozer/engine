using BroadcastTransferService.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Services;

public sealed record SourceResolutionResult(
    bool Found,
    string ResolvedPath,
    string TierUsed,
    long FileSizeBytes,
    List<string> CheckedCandidates);

/// <summary>
/// 3-Tier Media Source Resolver for Semerkand TV broadcast infrastructure:
///   Tier 1:  LIBEROMAMSK.dbo.FileLocations (storageId=1 / isMain=1 -> \\192.168.3.70\tv_mam\HighRes\...)
///   Tier 2a: Manifest smbHighResUncPath (automatically rewritten 10.34.203.254 -> 172.30.6.70)
///   Tier 2b: Cached \\172.30.6.70\tv_yayin_arsiv filename index (for manual .lpl / missing MAM HighRes rows)
///   Tier 3:  Optional backup storages (ONLY when AllowBackupStorageFallback=true — 207 disabled by default!)
/// </summary>
public sealed class SourcePathResolver
{
    private readonly LiveConfigStore _cfg;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly ILogger<SourcePathResolver> _logger;
    private readonly SemaphoreSlim _archiveIndexLock = new(1, 1);
    private Dictionary<string, List<string>> _archiveIndex = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _archiveIndexBuiltUtc = DateTime.MinValue;

    public SourcePathResolver(
        LiveConfigStore cfg,
        SmbShareAuthenticator smbAuth,
        ILogger<SourcePathResolver> logger)
    {
        _cfg = cfg;
        _smbAuth = smbAuth;
        _logger = logger;
    }

    public string ApplyHostRewrites(string? uncPath)
    {
        if (string.IsNullOrWhiteSpace(uncPath)) return "";
        string p = uncPath.Trim().Replace('/', '\\');
        foreach (var kv in _cfg.Current.HostRewrites)
        {
            string fromPrefix = @"\\" + kv.Key + @"\";
            string toPrefix = @"\\" + kv.Value + @"\";
            if (p.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase))
            {
                p = toPrefix + p.Substring(fromPrefix.Length);
                break;
            }
        }
        return p;
    }

    public async Task<SourceResolutionResult> ResolveAsync(TransferJobDto job, CancellationToken ct)
    {
        var checkedPaths = new List<string>();

        // 1. Tier 1: Libero MAM HighRes (storageId=1 / isMain=1)
        var opt = _cfg.Current;
        var tier1Candidates = await QueryMamPathsAsync(
            job.MamFileId, job.LplFileId, new[] { opt.MamSql.HighResStorageId }, mainOnly: true, ct);
        foreach (string raw in tier1Candidates)
        {
            string p = ApplyHostRewrites(raw);
            if (TryVerifyReadableFile(p, checkedPaths, out long size))
                return new SourceResolutionResult(true, p, "TIER1_MAM_HIGHRES", size, checkedPaths);
        }

        // 2a. Tier 2: Manifest hint path (e.g. \\10.34.203.254\tv_yayin_arsiv\... -> \\172.30.6.70\tv_yayin_arsiv\...)
        if (!string.IsNullOrWhiteSpace(job.SourcePathHint))
        {
            string p = ApplyHostRewrites(job.SourcePathHint);
            if (!IsBlockedBackupHost(p, opt) && TryVerifyReadableFile(p, checkedPaths, out long size))
                return new SourceResolutionResult(true, p, "TIER2_ARCHIVE_SMB", size, checkedPaths);
        }

        // 2b. Tier 2B: Cached \\172.30.6.70\tv_yayin_arsiv index (handles manual .lpl & clips missing MAM HighRes rows)
        if (!string.IsNullOrWhiteSpace(opt.ArchiveRoot))
        {
            var archCandidates = await LookupArchivePathsAsync(opt.ArchiveRoot, job.TargetFileName, job.LplFileId, ct);
            foreach (string p in archCandidates)
            {
                if (TryVerifyReadableFile(p, checkedPaths, out long size))
                    return new SourceResolutionResult(true, p, "TIER2B_ARCHIVE_INDEX", size, checkedPaths);
            }
        }

        // 3. Tier 3: Optional backup storages (ONLY when AllowBackupStorageFallback is explicitly enabled — 207 disabled!)
        if (opt.MamSql.AllowBackupStorageFallback && opt.MamSql.FallbackBackupStorageIds.Length > 0)
        {
            var tier3Candidates = await QueryMamPathsAsync(
                job.MamFileId, job.LplFileId, opt.MamSql.FallbackBackupStorageIds, mainOnly: false, ct);
            foreach (string raw in tier3Candidates)
            {
                string p = ApplyHostRewrites(raw);
                if (TryVerifyReadableFile(p, checkedPaths, out long size))
                    return new SourceResolutionResult(true, p, "TIER3_BACKUP_STORAGE", size, checkedPaths);
            }
        }

        return new SourceResolutionResult(false, "", "NONE", 0, checkedPaths);
    }

    private static bool IsBlockedBackupHost(string path, TransferServiceOptions opt)
    {
        if (opt.MamSql.AllowBackupStorageFallback) return false;
        return path.Contains(@"\\192.168.3.207\", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<string>> LookupArchivePathsAsync(
        string archiveRoot, string targetFileName, string lplFileId, CancellationToken ct)
    {
        await EnsureArchiveIndexAsync(archiveRoot, ct);

        var results = new List<string>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(targetFileName))
        {
            keys.Add(Path.GetFileName(targetFileName.Trim()));
            keys.Add(Path.GetFileNameWithoutExtension(targetFileName.Trim()) + ".mxf");
        }
        if (!string.IsNullOrWhiteSpace(lplFileId))
        {
            keys.Add(Path.GetFileNameWithoutExtension(lplFileId.Trim()) + ".mxf");
        }

        foreach (string k in keys)
        {
            if (_archiveIndex.TryGetValue(k, out var hits))
            {
                foreach (string h in hits)
                {
                    if (!results.Contains(h, StringComparer.OrdinalIgnoreCase))
                        results.Add(h);
                }
            }
        }

        // Prefer primary broadcast archive folders over z_bilgi-islem-gecici / Duplicate Files
        results.Sort((a, b) =>
        {
            int pa = a.Contains("z_bilgi-islem", StringComparison.OrdinalIgnoreCase) || a.Contains("Duplicate", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            int pb = b.Contains("z_bilgi-islem", StringComparison.OrdinalIgnoreCase) || b.Contains("Duplicate", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            return pa.CompareTo(pb);
        });
        return results;
    }

    private async Task EnsureArchiveIndexAsync(string archiveRoot, CancellationToken ct)
    {
        if (_archiveIndex.Count > 0 && (DateTime.UtcNow - _archiveIndexBuiltUtc).TotalMinutes < 15)
            return;

        await _archiveIndexLock.WaitAsync(ct);
        try
        {
            if (_archiveIndex.Count > 0 && (DateTime.UtcNow - _archiveIndexBuiltUtc).TotalMinutes < 15)
                return;

            var fresh = await Task.Run(() =>
            {
                var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    _smbAuth.EnsureConnected(archiveRoot);
                    if (!Directory.Exists(archiveRoot)) return map;

                    var opts = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
                    };
                    foreach (string fullPath in Directory.EnumerateFiles(archiveRoot, "*.mxf", opts))
                    {
                        if (ct.IsCancellationRequested) break;
                        string fn = Path.GetFileName(fullPath);
                        if (string.IsNullOrEmpty(fn)) continue;
                        if (!map.TryGetValue(fn, out var list))
                        {
                            list = new List<string>(1);
                            map[fn] = list;
                        }
                        list.Add(fullPath);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Archive index scan warning for {Root}", archiveRoot);
                }
                return map;
            }, ct);

            if (fresh.Count > 0)
            {
                _archiveIndex = fresh;
                _archiveIndexBuiltUtc = DateTime.UtcNow;
                _logger.LogInformation("Archive index built for {Root}: {Count} unique MXF filenames.", archiveRoot, fresh.Count);
            }
        }
        finally
        {
            _archiveIndexLock.Release();
        }
    }

    private bool TryVerifyReadableFile(string path, List<string> checkedPaths, out long sizeBytes)
    {
        sizeBytes = 0;
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (checkedPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) return false;
        checkedPaths.Add(path);

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && dir.StartsWith(@"\\"))
                _smbAuth.EnsureConnected(dir);

            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            if (fi.Length <= 0) return false;
            sizeBytes = fi.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<List<string>> QueryMamPathsAsync(
        int? mamFileId,
        string lplFileId,
        int[] storageIds,
        bool mainOnly,
        CancellationToken ct)
    {
        var mamSql = _cfg.Current.MamSql;
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(mamSql.Server)) return results;

        try
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = mamSql.Server,
                InitialCatalog = mamSql.Database,
                UserID = mamSql.User,
                Password = mamSql.Password,
                Encrypt = false,
                TrustServerCertificate = true,
                ConnectTimeout = 5
            };

            await using var conn = new SqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);

            string stCsv = string.Join(",", storageIds.Select(i => i.ToString()));
            string storageClause = mainOnly
                ? $"(fl.storageId IN ({stCsv}) OR ISNULL(fl.isMain,0)=1)"
                : $"fl.storageId IN ({stCsv})";

            await using var cmd = conn.CreateCommand();
            if (mamFileId.HasValue && mamFileId.Value > 0)
            {
                cmd.CommandText = $@"
SELECT TOP 5 fl.filePath
FROM dbo.FileLocations fl
WHERE fl.fileId = @fid
  AND ISNULL(fl.deleted, 0) = 0
  AND {storageClause}
  AND ISNULL(fl.filePath, '') <> ''
ORDER BY ISNULL(fl.isMain, 0) DESC, fl.id DESC";
                cmd.Parameters.AddWithValue("@fid", mamFileId.Value);
            }
            else if (!string.IsNullOrWhiteSpace(lplFileId))
            {
                string baseName = Path.GetFileNameWithoutExtension(lplFileId.Trim());
                cmd.CommandText = $@"
SELECT TOP 5 fl.filePath
FROM dbo.Files f
JOIN dbo.FileLocations fl ON fl.fileId = f.fileId
WHERE ISNULL(f.deleted, 0) = 0
  AND ISNULL(fl.deleted, 0) = 0
  AND {storageClause}
  AND ISNULL(fl.filePath, '') <> ''
  AND (f.name = @base OR f.fileName = @base OR f.fileName = @mxf)
ORDER BY ISNULL(fl.isMain, 0) DESC, fl.id DESC";
                cmd.Parameters.AddWithValue("@base", baseName);
                cmd.Parameters.AddWithValue("@mxf", baseName + ".mxf");
            }
            else
            {
                return results;
            }

            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!r.IsDBNull(0))
                {
                    string p = r.GetString(0).Trim();
                    if (!string.IsNullOrEmpty(p)) results.Add(p);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MAM SQL path lookup failed for mamFileId={MamFileId} lpl={Lpl}", mamFileId, lplFileId);
        }

        return results;
    }
}
