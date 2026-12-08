using System.IO;
using Microsoft.Data.SqlClient;
using BroadcastControlUI.Models;

namespace BroadcastControlUI.Services;

public sealed class LiberoMamService
{
    private ControllerSettings _settings;

    public LiberoMamService(ControllerSettings settings)
    {
        _settings = settings;
    }

    public void UpdateSettings(ControllerSettings settings) => _settings = settings;

    private string BuildConnectionString(string? passwordOverride = null)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = _settings.MamServer,
            InitialCatalog = _settings.MamDatabase,
            UserID = _settings.MamUser,
            Password = passwordOverride ?? _settings.MamPassword,
            Encrypt = false,
            TrustServerCertificate = true,
            ConnectTimeout = 4
        };
        return csb.ConnectionString;
    }

    private async Task<SqlConnection> OpenConnectionAsync()
    {
        try
        {
            var conn = new SqlConnection(BuildConnectionString());
            await conn.OpenAsync();
            return conn;
        }
        catch (SqlException) when (_settings.MamPassword == "Passw0rd")
        {
            var conn = new SqlConnection(BuildConnectionString("Passw0rd*"));
            await conn.OpenAsync();
            _settings.MamPassword = "Passw0rd*";
            return conn;
        }
    }

    public async Task<(bool Ok, string Message, int TotalActiveFiles)> TestConnectionAsync()
    {
        try
        {
            await using var conn = await OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM dbo.Files WHERE ISNULL(deleted,0)=0 AND ISNULL(isDirectory,0)=0";
            int count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return (true, $"MAM Bağlı ({_settings.MamServer}/{_settings.MamDatabase} — {count:N0} klip)", count);
        }
        catch (Exception ex)
        {
            return (false, $"MAM bağlantı hatası: {ex.Message}", 0);
        }
    }

    public async Task<List<MamCategoryDto>> GetCategoriesAsync()
    {
        var list = new List<MamCategoryDto> { new() { CategoryId = 0, CategoryName = "Tümü" } };
        try
        {
            await using var conn = await OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT categoryId, categoryName FROM dbo.Categories ORDER BY categoryName";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new MamCategoryDto
                {
                    CategoryId = r.GetInt32(0),
                    CategoryName = r.IsDBNull(1) ? "" : r.GetString(1)
                });
            }
        }
        catch { }
        return list;
    }

    public async Task<List<MamMediaItemDto>> SearchMediaAsync(
        string query,
        int categoryId,
        bool onlyOnPlayoutServer,
        bool requireQuery = true,
        CancellationToken ct = default)
    {
        var results = new List<MamMediaItemDto>();
        string trimmed = (query ?? "").Trim();

        // Kullanıcı talebi: Arama kutusu boşken Libero MAM DB'den gereksiz toplu veri çekme
        if (requireQuery && string.IsNullOrWhiteSpace(trimmed))
            return results;

        await using var conn = await OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 20;

        string filterWhere = "WHERE ISNULL(f.deleted,0)=0 AND ISNULL(f.isDirectory,0)=0";
        string orderBy = "ORDER BY f.fileId DESC";

        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            var tokens = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string pName = $"@tok{i}";
                string tok = tokens[i];
                if (int.TryParse(tok, out int exactId))
                {
                    string pId = $"@id{i}";
                    filterWhere += $" AND (f.fileId = {pId} OR CAST(f.fileId AS NVARCHAR(24)) LIKE {pName} OR f.name LIKE {pName} OR f.fileName LIKE {pName} OR ISNULL(f.tags,'') LIKE {pName})";
                    cmd.Parameters.AddWithValue(pId, exactId);
                }
                else
                {
                    filterWhere += $" AND (f.name LIKE {pName} OR f.fileName LIKE {pName} OR ISNULL(f.tags,'') LIKE {pName})";
                }
                cmd.Parameters.AddWithValue(pName, "%" + tok + "%");
            }

            if (int.TryParse(trimmed, out int directId))
            {
                cmd.Parameters.AddWithValue("@exactDirectId", directId);
                orderBy = "ORDER BY CASE WHEN f.fileId = @exactDirectId THEN 0 ELSE 1 END, f.fileId DESC";
            }
            else
            {
                cmd.Parameters.AddWithValue("@prefixQ", trimmed + "%");
                orderBy = "ORDER BY CASE WHEN f.name LIKE @prefixQ OR f.fileName LIKE @prefixQ THEN 0 ELSE 1 END, f.fileId DESC";
            }
        }
        if (categoryId > 0)
        {
            filterWhere += " AND f.categoryId = @catId";
            cmd.Parameters.AddWithValue("@catId", categoryId);
        }
        if (onlyOnPlayoutServer)
        {
            filterWhere += " AND EXISTS (SELECT 1 FROM dbo.FileLocations fl WHERE fl.fileId=f.fileId AND fl.storageId=@stId AND ISNULL(fl.deleted,0)=0 AND ISNULL(fl.transferred,1)=1)";
        }

        cmd.Parameters.AddWithValue("@stId", _settings.MamPlayoutStorageId);

        // Sonuç sayısında kısıtlama yok (tüm eşleşen kayıtlar gelir, UI DataGrid sanal kaydırma ile hızlı gösterir)
        cmd.CommandText = $@"
SELECT
    f.fileId,
    ISNULL(f.name, '') AS clipName,
    ISNULL(f.fileName, '') AS fileName,
    ISNULL(f.duration, 0) AS durationMs,
    ISNULL(f.width, 1920) AS width,
    ISNULL(f.height, 1080) AS height,
    ISNULL(f.codec, '') AS codec,
    ISNULL(f.fileSize, 0) AS fileSize,
    ISNULL(c.categoryName, '') AS categoryName,
    f.fileCreateTime,
    (SELECT TOP 1 fl.filePath FROM dbo.FileLocations fl
     WHERE fl.fileId=f.fileId AND fl.storageId=@stId AND ISNULL(fl.deleted,0)=0
     ORDER BY fl.id DESC) AS playoutPath,
    (SELECT TOP 1 fl.filePath FROM dbo.FileLocations fl
     WHERE fl.fileId=f.fileId AND fl.isMain=1 AND ISNULL(fl.deleted,0)=0
     ORDER BY fl.id DESC) AS highResPath
FROM dbo.Files f
LEFT JOIN dbo.Categories c ON c.categoryId = f.categoryId
{filterWhere}
{orderBy}";

        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            int fileId = r.GetInt32(0);
            string clipName = r.GetString(1);
            string fileName = r.GetString(2);
            long durMs = Convert.ToInt64(r.GetValue(3));
            int w = Convert.ToInt32(r.GetValue(4));
            int h = Convert.ToInt32(r.GetValue(5));
            string codec = r.GetString(6);
            long fsize = Convert.ToInt64(r.GetValue(7));
            string cat = r.GetString(8);
            DateTime created = r.IsDBNull(9) ? DateTime.MinValue : r.GetDateTime(9);
            string playoutPath = r.IsDBNull(10) ? "" : r.GetString(10);
            string highResPath = r.IsDBNull(11) ? "" : r.GetString(11);

            string resolvedFileName = !string.IsNullOrEmpty(playoutPath)
                ? Path.GetFileName(playoutPath)
                : (!string.IsNullOrEmpty(fileName) ? fileName : clipName + ".mxf");

            results.Add(new MamMediaItemDto
            {
                FileId = fileId,
                Name = string.IsNullOrEmpty(clipName) ? Path.GetFileNameWithoutExtension(resolvedFileName) : clipName,
                FileName = resolvedFileName,
                DurationMs = durMs,
                Width = w,
                Height = h,
                Codec = codec,
                FileSizeBytes = fsize,
                CategoryName = cat,
                CreatedAt = created,
                OnPlayoutServer = !string.IsNullOrEmpty(playoutPath),
                PlayoutUncPath = playoutPath,
                HighResPath = highResPath
            });
        }
        return results;
    }

    public static string RewriteToControllerNas(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        string p = rawPath.Trim();
        p = p.Replace(@"\\10.34.203.254\", @"\\172.30.6.70\", StringComparison.OrdinalIgnoreCase);
        p = p.Replace(@"\\192.168.3.70\", @"\\172.30.6.70\", StringComparison.OrdinalIgnoreCase);
        return p;
    }

    public static string ClassifyStoragePath(string path, int storageId)
    {
        string low = (path ?? "").ToLowerInvariant();
        if (low.Contains("tv_yayin_arsiv")) return "📂 Yayın Arşivi (172.30.6.70)";
        if (low.Contains("tv_mam")) return "🗄 TV MAM (172.30.6.70)";
        if (low.Contains("clipssemtv") || low.Contains(@"\clips\") || storageId == 4) return "📺 Yayın Sunucusu (D:\\Clips)";
        if (storageId is 5 or 6) return "🛡 Yedek Yayın Deposu";
        return $"💾 Depo #{storageId}";
    }

    public async Task<MamClipDetailsDto?> LookupClipDetailsAsync(string fileNameOrTitle, int? knownFileId = null, CancellationToken ct = default)
    {
        string baseName = Path.GetFileNameWithoutExtension((fileNameOrTitle ?? "").Trim());
        string fullFile = Path.GetFileName((fileNameOrTitle ?? "").Trim());
        if (string.IsNullOrWhiteSpace(baseName) && !(knownFileId.HasValue && knownFileId.Value > 0))
            return null;

        try
        {
            await using var conn = await OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 8;

            if (knownFileId.HasValue && knownFileId.Value > 0)
            {
                cmd.CommandText = @"
SELECT TOP 1
    f.fileId, ISNULL(f.name, ''), ISNULL(f.fileName, ''), ISNULL(f.duration, 0),
    ISNULL(f.width, 0), ISNULL(f.height, 0), ISNULL(f.codec, ''), ISNULL(f.fileSize, 0),
    ISNULL(c.categoryName, ''), f.fileCreateTime
FROM dbo.Files f
LEFT JOIN dbo.Categories c ON c.categoryId = f.categoryId
WHERE f.fileId = @fid AND ISNULL(f.deleted, 0) = 0";
                cmd.Parameters.AddWithValue("@fid", knownFileId.Value);
            }
            else
            {
                cmd.CommandText = @"
SELECT TOP 1
    f.fileId, ISNULL(f.name, ''), ISNULL(f.fileName, ''), ISNULL(f.duration, 0),
    ISNULL(f.width, 0), ISNULL(f.height, 0), ISNULL(f.codec, ''), ISNULL(f.fileSize, 0),
    ISNULL(c.categoryName, ''), f.fileCreateTime
FROM dbo.Files f
LEFT JOIN dbo.Categories c ON c.categoryId = f.categoryId
WHERE ISNULL(f.deleted, 0) = 0 AND ISNULL(f.isDirectory, 0) = 0
  AND (f.name = @base OR f.fileName = @base OR f.fileName = @full OR f.fileName = @mxf
       OR EXISTS (SELECT 1 FROM dbo.FileLocations fl WHERE fl.fileId=f.fileId AND ISNULL(fl.deleted,0)=0 AND fl.filePath LIKE @likeEnd))
ORDER BY CASE WHEN f.name = @base OR f.fileName = @full OR f.fileName = @mxf THEN 0 ELSE 1 END, f.fileId DESC";
                cmd.Parameters.AddWithValue("@base", baseName);
                cmd.Parameters.AddWithValue("@full", fullFile);
                cmd.Parameters.AddWithValue("@mxf", baseName + ".mxf");
                cmd.Parameters.AddWithValue("@likeEnd", @"%\" + (string.IsNullOrEmpty(fullFile) ? baseName + ".mxf" : fullFile));
            }

            MamClipDetailsDto? details = null;
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                if (await r.ReadAsync(ct))
                {
                    details = new MamClipDetailsDto
                    {
                        FileId = r.GetInt32(0),
                        Name = r.GetString(1),
                        FileName = r.GetString(2),
                        DurationMs = Convert.ToInt64(r.GetValue(3)),
                        Width = Convert.ToInt32(r.GetValue(4)),
                        Height = Convert.ToInt32(r.GetValue(5)),
                        Codec = r.GetString(6),
                        FileSizeBytes = Convert.ToInt64(r.GetValue(7)),
                        CategoryName = r.GetString(8),
                        CreatedAt = r.IsDBNull(9) ? DateTime.MinValue : r.GetDateTime(9)
                    };
                }
            }

            if (details == null) return null;

            await using var locCmd = conn.CreateCommand();
            locCmd.CommandTimeout = 8;
            locCmd.CommandText = @"
SELECT fl.storageId, ISNULL(fl.filePath, ''), ISNULL(fl.isMain, 0)
FROM dbo.FileLocations fl
WHERE fl.fileId = @fid AND ISNULL(fl.deleted, 0) = 0 AND ISNULL(fl.filePath, '') <> ''
ORDER BY ISNULL(fl.isMain, 0) DESC, fl.id DESC";
            locCmd.Parameters.AddWithValue("@fid", details.FileId);

            await using var lr = await locCmd.ExecuteReaderAsync(ct);
            while (await lr.ReadAsync(ct))
            {
                int stId = Convert.ToInt32(lr.GetValue(0));
                string rawP = lr.GetString(1).Trim();
                bool isMain = Convert.ToInt32(lr.GetValue(2)) != 0;
                string normP = RewriteToControllerNas(rawP);
                details.Locations.Add(new MamLocationEntryDto
                {
                    StorageId = stId,
                    RawPath = rawP,
                    NormalizedPath = normP,
                    IsMain = isMain,
                    LocationLabel = ClassifyStoragePath(normP, stId)
                });
            }

            return details;
        }
        catch
        {
            return null;
        }
    }

    public static string SuggestLogoForItem(string title, string category, bool autoEnabled)
    {
        if (!autoEnabled) return "";
        string lowTitle = (title ?? "").ToLowerInvariant();
        string lowCat = (category ?? "").ToLowerInvariant();
        if (lowCat.Contains("reklam") || lowTitle.StartsWith("reklam") || lowTitle.StartsWith("r_"))
            return "Semerkand_Tv_Logo_Corner_HD_Reklam.png";
        if (lowTitle.Contains("tekrar"))
            return "Semerkand_Tv_Logo_Corner_HD_Tekrar.mov";
        if (lowTitle.Contains("canli") || lowTitle.Contains("canlı"))
            return "Semerkand_Tv_Logo_Corner_HD_Canli.mov";
        return "";
    }
}
