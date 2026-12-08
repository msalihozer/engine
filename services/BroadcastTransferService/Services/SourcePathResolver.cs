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
///   Tier 1: LIBEROMAMSK.dbo.FileLocations (storageId=1 / isMain=1 -> \\192.168.3.70\tv_mam\HighRes\...)
///   Tier 2: Manifest smbHighResUncPath (automatically rewritten 10.34.203.254 -> 192.168.3.254)
///   Tier 3: LIBEROMAMSK.dbo.FileLocations fallback storages (storageId IN (5,6) -> Backup 207/208)
/// </summary>
public sealed class SourcePathResolver
{
    private readonly LiveConfigStore _cfg;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly ILogger<SourcePathResolver> _logger;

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

        // 2. Tier 2: Manifest hint path (e.g. \\10.34.203.254\tv_yayin_arsiv\... -> \\172.30.6.70\tv_yayin_arsiv\...)
        if (!string.IsNullOrWhiteSpace(job.SourcePathHint))
        {
            string p = ApplyHostRewrites(job.SourcePathHint);
            if (TryVerifyReadableFile(p, checkedPaths, out long size))
                return new SourceResolutionResult(true, p, "TIER2_ARCHIVE_SMB", size, checkedPaths);
        }

        // 3. Tier 3: Libero MAM backup storages (e.g. storageId 5, 6)
        if (opt.MamSql.FallbackBackupStorageIds.Length > 0)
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
