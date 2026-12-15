using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace BroadcastControlUI.Services;

public sealed class DailySyncRow : INotifyPropertyChanged
{
    public int OrderNo { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int DurationSec { get; set; }
    public string RowType { get; set; } = "PROGRAM";
    public string Title { get; set; } = "";
    public string ProgramTitle { get; set; } = "";
    public string Category { get; set; } = "";
    public string EpisodeNo { get; set; } = "";
    public string PartNo { get; set; } = "";
    public string Note { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string LplFileId { get; set; } = "";
    public string TargetFileName { get; set; } = "";
    public string LogoName { get; set; } = "";
    public string ResolvedLogoFile { get; set; } = "";
    public int? MamFileId { get; set; }
    public string MamFileUid { get; set; } = "";
    public string PhysicalFileName { get; set; } = "";
    public string SmbHighResPath { get; set; } = "";
    public bool ExistsOnSmb { get; set; }
    public string MamServerPath { get; set; } = "";
    public bool HasProxy { get; set; }
    public string LowResServerPath { get; set; } = "";
    public string ProxyExtension { get; set; } = ".mp4";
    public long ExpectedSizeBytes { get; set; }
    public double FileSizeMb { get; set; }
    public string Codec { get; set; } = "";
    public string Resolution { get; set; } = "";
    public int Fps { get; set; } = 25;
    public long BitRate { get; set; }
    public long InFrame { get; set; }
    public long OutFrame { get; set; } = -1;

    public string SizeFormatted => ExpectedSizeBytes >= 1024L * 1024L * 1024L
        ? $"{ExpectedSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
        : (FileSizeMb >= 1024.0
            ? $"{FileSizeMb / 1024.0:F2} GB"
            : (FileSizeMb > 0 ? $"{FileSizeMb:F1} MB" : (ExpectedSizeBytes > 0 ? $"{ExpectedSizeBytes / (1024.0 * 1024.0):F1} MB" : "")));

    private string _status = "KONTROL";
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusBrush));
            OnPropertyChanged(nameof(RowBgBrush));
        }
    }

    private string _progressText = "";
    public string ProgressText
    {
        get => _progressText;
        set { if (_progressText != value) { _progressText = value; OnPropertyChanged(); } }
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        set
        {
            if (_errorText == value) return;
            _errorText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TooltipText));
        }
    }

    public string TooltipText => string.IsNullOrWhiteSpace(ErrorText)
        ? $"{Title} ({TargetFileName}) — Durum: {Status}"
        : $"{Title} ({TargetFileName})\nDurum: {Status}\nDetay: {ErrorText}";

    private long? _activeJobId;
    public long? ActiveJobId
    {
        get => _activeJobId;
        set { if (_activeJobId != value) { _activeJobId = value; OnPropertyChanged(); } }
    }

    public string DurationFormatted => TimeSpan.FromSeconds(Math.Max(0, DurationSec)).ToString(@"hh\:mm\:ss");

    public static bool IsLightTheme { get; set; }

    public Brush StatusBrush => IsLightTheme
        ? Status switch
        {
            "HAZIR"          => new SolidColorBrush(Color.FromRgb(21, 128, 61)),
            "AKTARILIYOR"    => new SolidColorBrush(Color.FromRgb(29, 78, 216)),
            "DOĞRULANIYOR"   => new SolidColorBrush(Color.FromRgb(3, 105, 161)),
            "KUYRUKTA"       => new SolidColorBrush(Color.FromRgb(161, 98, 7)),
            "ON-AIR BEKLEME" => new SolidColorBrush(Color.FromRgb(194, 65, 12)),
            "EKSİK"          => new SolidColorBrush(Color.FromRgb(185, 28, 28)),
            "HATA"           => new SolidColorBrush(Color.FromRgb(153, 27, 27)),
            _                => new SolidColorBrush(Color.FromRgb(71, 85, 105))
        }
        : Status switch
        {
            "HAZIR"          => Brushes.LightGreen,
            "AKTARILIYOR"    => Brushes.DeepSkyBlue,
            "DOĞRULANIYOR"   => Brushes.Cyan,
            "KUYRUKTA"       => Brushes.Khaki,
            "ON-AIR BEKLEME" => Brushes.Orange,
            "EKSİK"          => Brushes.Salmon,
            "HATA"           => Brushes.OrangeRed,
            _                => Brushes.Silver
        };

    public Brush RowBgBrush => IsLightTheme
        ? Status switch
        {
            "HAZIR"        => new SolidColorBrush(Color.FromRgb(215, 232, 228)),
            "AKTARILIYOR"  => new SolidColorBrush(Color.FromRgb(212, 226, 240)),
            "DOĞRULANIYOR" => new SolidColorBrush(Color.FromRgb(209, 233, 238)),
            "KUYRUKTA"     => new SolidColorBrush(Color.FromRgb(236, 229, 206)),
            "EKSİK"        => new SolidColorBrush(Color.FromRgb(239, 217, 219)),
            "HATA"         => new SolidColorBrush(Color.FromRgb(238, 205, 208)),
            _              => new SolidColorBrush(Color.FromRgb(230, 234, 239))
        }
        : Status switch
        {
            "HAZIR"        => new SolidColorBrush(Color.FromRgb(22, 34, 26)),
            "AKTARILIYOR"  => new SolidColorBrush(Color.FromRgb(20, 34, 48)),
            "DOĞRULANIYOR" => new SolidColorBrush(Color.FromRgb(20, 40, 44)),
            "KUYRUKTA"     => new SolidColorBrush(Color.FromRgb(38, 36, 22)),
            "EKSİK"        => new SolidColorBrush(Color.FromRgb(46, 24, 24)),
            "HATA"         => new SolidColorBrush(Color.FromRgb(58, 20, 20)),
            _              => new SolidColorBrush(Color.FromRgb(26, 28, 34))
        };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DailyManifestLoadResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string BroadcastDate { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string ListCode { get; set; } = "A";
    public string SourceDir { get; set; } = "";
    public string ManifestFileName { get; set; } = "";
    public string CsvFileName { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
    public string PublishedBy { get; set; } = "";
    public List<DailySyncRow> Items { get; set; } = new();
}

/// <summary>
/// Loads Semerkand Web Planning exports from \\172.30.6.70\tv_it\Yayin_Listeleri\{YYYY-MM-DD}\{Channel}\
/// Primary: *_manifest.json (schemaVersion 1.0). Fallback: *.lpl (with Python False/True normalization).
/// Rewrites 10.34.203.254 -> 192.168.3.254 and maps logoName -> D:\Logo (.mov / .png).
/// </summary>
public static class DailyManifestLoader
{
    public static DailyManifestLoadResult LoadFromShare(
        string shareRoot,
        DateTime date,
        string channelCode,
        IEnumerable<string>? availableLogoFiles = null)
    {
        var result = new DailyManifestLoadResult
        {
            BroadcastDate = date.ToString("yyyy-MM-dd"),
            ChannelCode = channelCode,
            ChannelName = channelCode
        };

        string folder = Path.Combine(shareRoot, date.ToString("yyyy-MM-dd"), channelCode);
        result.SourceDir = folder;

        if (!Directory.Exists(folder))
        {
            result.Error = $"Yayın listesi klasörü bulunamadı: {folder}";
            return result;
        }

        string? manifestPath = Directory.GetFiles(folder, "*_manifest.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        string? csvPath = Directory.GetFiles(folder, "*.csv")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(manifestPath))
        {
            var res = ParseManifestJson(manifestPath, date, channelCode, availableLogoFiles);
            if (res.Ok && !string.IsNullOrEmpty(csvPath))
            {
                MergeCsvDetails(res, csvPath);
            }
            return res;
        }

        if (!string.IsNullOrEmpty(csvPath))
            return ParseCsvFile(csvPath, date, channelCode, availableLogoFiles);

        string? lplPath = Directory.GetFiles(folder, "*.lpl")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(lplPath))
            return ParseLplFallback(lplPath, date, channelCode, availableLogoFiles);

        result.Error = $"Klasörde *_manifest.json, *.csv veya *.lpl dosyası bulunamadı: {folder}";
        return result;
    }

    public static DailyManifestLoadResult? LoadLatestAvailableForChannel(
        string shareRoot,
        string channelCode,
        IEnumerable<string>? availableLogoFiles = null)
    {
        if (string.IsNullOrWhiteSpace(shareRoot) || !Directory.Exists(shareRoot)) return null;
        try
        {
            // Try today first, then most recent available date directory
            var today = LoadFromShare(shareRoot, DateTime.Today, channelCode, availableLogoFiles);
            if (today.Ok && today.Items.Count > 0) return today;

            var dirs = Directory.GetDirectories(shareRoot)
                .Select(d => new { Full = d, Name = Path.GetFileName(d) })
                .OrderByDescending(x => x.Name, StringComparer.Ordinal)
                .Take(10);

            foreach (var d in dirs)
            {
                if (DateTime.TryParse(d.Name, out var dt))
                {
                    var res = LoadFromShare(shareRoot, dt, channelCode, availableLogoFiles);
                    if (res.Ok && res.Items.Count > 0) return res;
                }
            }
        }
        catch { }
        return null;
    }

    public static DailyManifestLoadResult ParseManifestJson(
        string filePath,
        DateTime date,
        string channelCode,
        IEnumerable<string>? availableLogoFiles = null)
    {
        var res = new DailyManifestLoadResult
        {
            BroadcastDate = date.ToString("yyyy-MM-dd"),
            ChannelCode = channelCode,
            ChannelName = channelCode,
            SourceDir = Path.GetDirectoryName(filePath) ?? "",
            ManifestFileName = Path.GetFileName(filePath)
        };

        try
        {
            byte[] raw = File.ReadAllBytes(filePath);
            res.ManifestSha256 = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (root.TryGetProperty("broadcast", out var bc))
            {
                string d = GetStr(bc, "date");
                if (!string.IsNullOrWhiteSpace(d)) res.BroadcastDate = d;
                string cn = GetStr(bc, "channelName");
                if (!string.IsNullOrWhiteSpace(cn)) res.ChannelName = cn;
                string lc = GetStr(bc, "listCode");
                if (!string.IsNullOrWhiteSpace(lc)) res.ListCode = lc;
                res.PublishedBy = GetStr(bc, "publishedBy");
            }

            if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                int seq = 0;
                foreach (var it in itemsEl.EnumerateArray())
                {
                    seq++;
                    string lplFileId = GetStr(it, "lplFileId");
                    if (string.IsNullOrWhiteSpace(lplFileId)) continue;

                    int? mamId = null;
                    string mamUid = "";
                    string physName = "";
                    if (it.TryGetProperty("mam", out var mamEl) && mamEl.ValueKind == JsonValueKind.Object)
                    {
                        int fid = GetInt(mamEl, "fileId", 0);
                        if (fid > 0) mamId = fid;
                        mamUid = GetStr(mamEl, "fileUID");
                        physName = GetStr(mamEl, "physicalFileName");
                    }

                    string smbPath = "";
                    bool existsOnSmb = false;
                    string mamServerPath = "";
                    if (it.TryGetProperty("paths", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                    {
                        smbPath = RewriteArchiveIp(GetStr(pEl, "smbHighResUncPath"));
                        existsOnSmb = GetBool(pEl, "existsOnSmb", !string.IsNullOrEmpty(smbPath));
                        mamServerPath = RewriteArchiveIp(GetStr(pEl, "mamServerPath"));
                    }

                    bool hasProxy = false;
                    string lowResPath = "";
                    string proxyExt = ".mp4";
                    if (it.TryGetProperty("proxy", out var prEl) && prEl.ValueKind == JsonValueKind.Object)
                    {
                        hasProxy = GetBool(prEl, "hasProxy", false);
                        lowResPath = RewriteArchiveIp(GetStr(prEl, "lowResServerPath"));
                        proxyExt = GetStr(prEl, "proxyExtension", ".mp4");
                    }

                    long expSize = 0;
                    double sizeMb = 0;
                    string codec = "";
                    string resStr = "";
                    int fps = 25;
                    long bitRate = 0;
                    if (it.TryGetProperty("technical", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
                    {
                        expSize = GetLong(tEl, "fileSizeBytes", 0);
                        sizeMb = GetDouble(tEl, "fileSizeMb", expSize > 0 ? expSize / (1024.0 * 1024.0) : 0);
                        codec = GetStr(tEl, "codec");
                        int w = GetInt(tEl, "width", 0);
                        int h = GetInt(tEl, "height", 0);
                        if (w > 0 && h > 0) resStr = $"{w}x{h}";
                        fps = GetInt(tEl, "fps", 25);
                        bitRate = GetLong(tEl, "bitRate", 0);
                    }

                    string note = "";
                    string company = "";
                    if (it.TryGetProperty("metadata", out var mEl) && mEl.ValueKind == JsonValueKind.Object)
                    {
                        note = GetStr(mEl, "note");
                        company = GetStr(mEl, "companyName");
                    }

                    string epNo = GetStrOrNum(it, "episodeNo");
                    string partNo = GetStrOrNum(it, "partNo");
                    string logoName = GetStr(it, "logoName");
                    string targetFn = lplFileId.Contains('.') ? lplFileId : lplFileId + ".mxf";
                    var (inF, outF) = ExtractTrimFrames(it);

                    res.Items.Add(new DailySyncRow
                    {
                        OrderNo = GetInt(it, "order", seq),
                        StartTime = GetStr(it, "startTime"),
                        EndTime = GetStr(it, "endTime"),
                        DurationSec = GetInt(it, "durationSec", 0),
                        RowType = GetStr(it, "rowType", "PROGRAM"),
                        Title = GetStr(it, "title", lplFileId),
                        ProgramTitle = GetStr(it, "programTitle"),
                        Category = GetStr(it, "category"),
                        EpisodeNo = epNo,
                        PartNo = partNo,
                        Note = note,
                        CompanyName = company,
                        LplFileId = lplFileId,
                        TargetFileName = targetFn,
                        LogoName = logoName,
                        ResolvedLogoFile = ResolveLogoFileName(logoName, availableLogoFiles),
                        MamFileId = mamId,
                        MamFileUid = mamUid,
                        PhysicalFileName = physName,
                        SmbHighResPath = smbPath,
                        ExistsOnSmb = existsOnSmb,
                        MamServerPath = mamServerPath,
                        HasProxy = hasProxy,
                        LowResServerPath = lowResPath,
                        ProxyExtension = proxyExt,
                        ExpectedSizeBytes = expSize,
                        FileSizeMb = sizeMb,
                        Codec = codec,
                        Resolution = resStr,
                        Fps = fps,
                        BitRate = bitRate,
                        InFrame = inF,
                        OutFrame = outF
                    });
                }
            }

            res.Items.Sort((a, b) => a.OrderNo.CompareTo(b.OrderNo));
            res.Ok = true;
        }
        catch (Exception ex)
        {
            res.Ok = false;
            res.Error = $"Manifest okuma hatası: {ex.Message}";
        }

        return res;
    }

    public static DailyManifestLoadResult LoadFromLocalFile(
        string filePath,
        string channelCode,
        IEnumerable<string>? availableLogoFiles = null)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        DateTime dt = DateTime.Today;
        // Try to infer DD.MM.YYYY or YYYY-MM-DD from filename (e.g. 15.12.2026_ListA.lpl)
        var fn = Path.GetFileName(filePath);
        var mTr = Regex.Match(fn, @"(\d{2})\.(\d{2})\.(\d{4})");
        if (mTr.Success && int.TryParse(mTr.Groups[1].Value, out int d1) &&
            int.TryParse(mTr.Groups[2].Value, out int m1) && int.TryParse(mTr.Groups[3].Value, out int y1))
        {
            try { dt = new DateTime(y1, m1, d1); } catch { }
        }
        else
        {
            var mIso = Regex.Match(fn, @"(\d{4})-(\d{2})-(\d{2})");
            if (mIso.Success && int.TryParse(mIso.Groups[1].Value, out int y2) &&
                int.TryParse(mIso.Groups[2].Value, out int m2) && int.TryParse(mIso.Groups[3].Value, out int d2))
            {
                try { dt = new DateTime(y2, m2, d2); } catch { }
            }
        }

        if (ext == ".json")
            return ParseManifestJson(filePath, dt, channelCode, availableLogoFiles);
        if (ext == ".csv")
            return ParseCsvFile(filePath, dt, channelCode, availableLogoFiles);
        return ParseLplFallback(filePath, dt, channelCode, availableLogoFiles);
    }

    private static DailyManifestLoadResult ParseLplFallback(
        string filePath,
        DateTime date,
        string channelCode,
        IEnumerable<string>? availableLogoFiles)
    {
        var res = new DailyManifestLoadResult
        {
            BroadcastDate = date.ToString("yyyy-MM-dd"),
            ChannelCode = channelCode,
            ChannelName = channelCode,
            SourceDir = Path.GetDirectoryName(filePath) ?? "",
            ManifestFileName = Path.GetFileName(filePath)
        };

        try
        {
            byte[] raw = File.ReadAllBytes(filePath);
            res.ManifestSha256 = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
            string text = File.ReadAllText(filePath);
            // Normalize Python-capitalized booleans/None seen in Libero .lpl files
            text = Regex.Replace(text, @":\s*False\b", ": false");
            text = Regex.Replace(text, @":\s*True\b", ": true");
            text = Regex.Replace(text, @":\s*None\b", ": null");

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                int seq = 0;
                foreach (var it in doc.RootElement.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    seq++;
                    string fid = GetStr(it, "FileId");
                    if (string.IsNullOrWhiteSpace(fid)) fid = GetStr(it, "FileID");
                    if (string.IsNullOrWhiteSpace(fid)) fid = GetStr(it, "FileName");
                    if (string.IsNullOrWhiteSpace(fid)) fid = GetStr(it, "Title");
                    if (string.IsNullOrWhiteSpace(fid)) continue;

                    string title = GetStr(it, "Title");
                    if (string.IsNullOrWhiteSpace(title)) title = GetStr(it, "FileName");
                    if (string.IsNullOrWhiteSpace(title)) title = fid;

                    string logo = GetStr(it, "LogoName");
                    if (string.IsNullOrWhiteSpace(logo)) logo = GetStr(it, "Logo");

                    long durRaw = GetLong(it, "Duration", 0);
                    if (durRaw <= 0 && it.TryGetProperty("MediaInfoOnServer1", out var mi1) && mi1.ValueKind == JsonValueKind.Object)
                        durRaw = GetLong(mi1, "Duration", 0);
                    int durSec = durRaw > 100000
                        ? (int)Math.Round(durRaw / 1000.0)
                        : (durRaw > 0 ? (int)Math.Round(durRaw / 25.0) : 0);

                    long tc1 = GetLong(it, "Tc1", 0);
                    long tc2 = GetLong(it, "Tc2", 0);
                    string targetFn = fid.Contains('.') ? fid : fid + ".mxf";
                    string cat = PlaylistFileService.InferCategoryFromClipName(title, targetFn);

                    res.Items.Add(new DailySyncRow
                    {
                        OrderNo = seq,
                        StartTime = GetStr(it, "StartTime"),
                        DurationSec = durSec,
                        RowType = cat == "Reklam" ? "REKLAM" : "PROGRAM",
                        Category = cat,
                        Title = title,
                        LplFileId = fid,
                        TargetFileName = targetFn,
                        LogoName = logo,
                        ResolvedLogoFile = ResolveLogoFileName(logo, availableLogoFiles),
                        InFrame = tc1 > 0 ? tc1 : 0,
                        OutFrame = tc2 > tc1 ? tc2 : -1
                    });
                }
            }
            res.Ok = true;
        }
        catch (Exception ex)
        {
            res.Ok = false;
            res.Error = $"LPL okuma hatası: {ex.Message}";
        }
        return res;
    }

    private static void MergeCsvDetails(DailyManifestLoadResult res, string csvPath)
    {
        try
        {
            var csvParsed = ParseCsvFile(csvPath, DateTime.Today, res.ChannelCode, null);
            if (!csvParsed.Ok || csvParsed.Items.Count == 0) return;
            res.CsvFileName = Path.GetFileName(csvPath);

            var byOrder = csvParsed.Items.ToDictionary(x => x.OrderNo, x => x);
            var byLpl = csvParsed.Items
                .Where(x => !string.IsNullOrWhiteSpace(x.LplFileId))
                .GroupBy(x => x.LplFileId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var row in res.Items)
            {
                if (!byOrder.TryGetValue(row.OrderNo, out var c) &&
                    !byLpl.TryGetValue(row.LplFileId, out c))
                    continue;

                if (string.IsNullOrWhiteSpace(row.Note) && !string.IsNullOrWhiteSpace(c.Note)) row.Note = c.Note;
                if (string.IsNullOrWhiteSpace(row.EpisodeNo) && !string.IsNullOrWhiteSpace(c.EpisodeNo)) row.EpisodeNo = c.EpisodeNo;
                if (string.IsNullOrWhiteSpace(row.PartNo) && !string.IsNullOrWhiteSpace(c.PartNo)) row.PartNo = c.PartNo;
                if (string.IsNullOrWhiteSpace(row.Category) && !string.IsNullOrWhiteSpace(c.Category)) row.Category = c.Category;
                if (string.IsNullOrWhiteSpace(row.Codec) && !string.IsNullOrWhiteSpace(c.Codec)) row.Codec = c.Codec;
                if (string.IsNullOrWhiteSpace(row.Resolution) && !string.IsNullOrWhiteSpace(c.Resolution)) row.Resolution = c.Resolution;
                if (string.IsNullOrWhiteSpace(row.SmbHighResPath) && !string.IsNullOrWhiteSpace(c.SmbHighResPath))
                {
                    row.SmbHighResPath = c.SmbHighResPath;
                    row.ExistsOnSmb = c.ExistsOnSmb;
                }
                if (string.IsNullOrWhiteSpace(row.PhysicalFileName) && !string.IsNullOrWhiteSpace(c.PhysicalFileName)) row.PhysicalFileName = c.PhysicalFileName;
                if (string.IsNullOrWhiteSpace(row.MamServerPath) && !string.IsNullOrWhiteSpace(c.MamServerPath)) row.MamServerPath = c.MamServerPath;
                if (string.IsNullOrWhiteSpace(row.LowResServerPath) && !string.IsNullOrWhiteSpace(c.LowResServerPath)) row.LowResServerPath = c.LowResServerPath;
                if (!row.HasProxy && c.HasProxy) row.HasProxy = true;
                if (!row.MamFileId.HasValue && c.MamFileId.HasValue) row.MamFileId = c.MamFileId;
                if (row.FileSizeMb <= 0 && c.FileSizeMb > 0) row.FileSizeMb = c.FileSizeMb;
            }
        }
        catch { }
    }

    public static DailyManifestLoadResult ParseCsvFile(
        string filePath,
        DateTime date,
        string channelCode,
        IEnumerable<string>? availableLogoFiles = null)
    {
        var res = new DailyManifestLoadResult
        {
            BroadcastDate = date.ToString("yyyy-MM-dd"),
            ChannelCode = channelCode,
            ChannelName = channelCode,
            SourceDir = Path.GetDirectoryName(filePath) ?? "",
            ManifestFileName = Path.GetFileName(filePath),
            CsvFileName = Path.GetFileName(filePath)
        };

        try
        {
            byte[] raw = File.ReadAllBytes(filePath);
            res.ManifestSha256 = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
            var lines = File.ReadAllLines(filePath);
            if (lines.Length < 2) return res;

            char sep = lines[0].Contains(';') ? ';' : ',';
            var headers = SplitCsvLine(lines[0], sep);
            var colMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < headers.Count; i++)
                colMap[headers[i].Trim().Trim('\uFEFF')] = i;

            string Col(List<string> cols, string name) =>
                colMap.TryGetValue(name, out int idx) && idx < cols.Count ? cols[idx].Trim() : "";

            for (int r = 1; r < lines.Length; r++)
            {
                if (string.IsNullOrWhiteSpace(lines[r])) continue;
                var cols = SplitCsvLine(lines[r], sep);
                string lpl = Col(cols, "LPL_FileId");
                string title = Col(cols, "Program_Klip_Adi");
                if (string.IsNullOrWhiteSpace(lpl)) lpl = title;
                if (string.IsNullOrWhiteSpace(lpl)) continue;

                int.TryParse(Col(cols, "Sira"), out int orderNo);
                int.TryParse(Col(cols, "Sure_Sn"), out int durSec);
                int? mamId = int.TryParse(Col(cols, "MAM_FileId"), out int mid) && mid > 0 ? mid : null;
                double.TryParse(Col(cols, "Boyut_MB"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double sizeMb);
                int.TryParse(Col(cols, "FPS"), out int fps);
                string smbPath = RewriteArchiveIp(Col(cols, "SMB_HighRes_Yolu"));
                string smbExistsStr = Col(cols, "SMB_Diskte_Var");
                bool existsSmb = smbExistsStr.Equals("EVET", StringComparison.OrdinalIgnoreCase) || smbExistsStr.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
                string proxyStr = Col(cols, "Proxy_Var");
                bool hasProxy = proxyStr.Equals("EVET", StringComparison.OrdinalIgnoreCase) || proxyStr.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
                string logoName = Col(cols, "LogoName");
                string targetFn = lpl.Contains('.') ? lpl : lpl + ".mxf";

                res.Items.Add(new DailySyncRow
                {
                    OrderNo = orderNo > 0 ? orderNo : r,
                    StartTime = Col(cols, "Giris_Saati"),
                    EndTime = Col(cols, "Cikis_Saati"),
                    DurationSec = durSec,
                    RowType = Col(cols, "Tur") is { Length: > 0 } rt ? rt : "PROGRAM",
                    Title = string.IsNullOrWhiteSpace(title) ? lpl : title,
                    ProgramTitle = string.IsNullOrWhiteSpace(title) ? lpl : title,
                    Category = Col(cols, "Kategori"),
                    EpisodeNo = Col(cols, "Bolum"),
                    PartNo = Col(cols, "Part"),
                    Note = Col(cols, "Not_Metadata"),
                    LplFileId = lpl,
                    TargetFileName = targetFn,
                    LogoName = logoName,
                    ResolvedLogoFile = ResolveLogoFileName(logoName, availableLogoFiles),
                    MamFileId = mamId,
                    PhysicalFileName = Col(cols, "Fiziksel_Dosya"),
                    SmbHighResPath = smbPath,
                    ExistsOnSmb = existsSmb,
                    MamServerPath = RewriteArchiveIp(Col(cols, "MAM_Sunucu_Yolu")),
                    HasProxy = hasProxy,
                    LowResServerPath = RewriteArchiveIp(Col(cols, "Proxy_Yolu")),
                    FileSizeMb = sizeMb,
                    ExpectedSizeBytes = sizeMb > 0 ? (long)(sizeMb * 1024.0 * 1024.0) : 0,
                    Codec = Col(cols, "Codec"),
                    Resolution = Col(cols, "Cozunurluk"),
                    Fps = fps > 0 ? fps : 25
                });
            }

            res.Ok = true;
        }
        catch (Exception ex)
        {
            res.Ok = false;
            res.Error = $"CSV okuma hatası: {ex.Message}";
        }
        return res;
    }

    private static List<string> SplitCsvLine(string line, char sep)
    {
        var list = new List<string>();
        bool inQuotes = false;
        var cur = new System.Text.StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else inQuotes = !inQuotes;
            }
            else if (c == sep && !inQuotes)
            {
                list.Add(cur.ToString());
                cur.Clear();
            }
            else
            {
                cur.Append(c);
            }
        }
        list.Add(cur.ToString());
        return list;
    }

    public static string RewriteArchiveIp(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\10.34.203.254\", StringComparison.OrdinalIgnoreCase))
            return @"\\172.30.6.70\" + p.Substring(@"\\10.34.203.254\".Length);
        if (p.StartsWith(@"\\192.168.3.70\", StringComparison.OrdinalIgnoreCase))
            return @"\\172.30.6.70\" + p.Substring(@"\\192.168.3.70\".Length);
        return p;
    }

    public static string ResolveLogoFileName(string logoName, IEnumerable<string>? availableLogoFiles)
    {
        if (string.IsNullOrWhiteSpace(logoName)) return "";
        string clean = logoName.Trim();

        if (availableLogoFiles != null)
        {
            foreach (var f in availableLogoFiles)
            {
                string fn = Path.GetFileName(f);
                string noExt = Path.GetFileNameWithoutExtension(fn);
                if (string.Equals(fn, clean, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(noExt, clean, StringComparison.OrdinalIgnoreCase))
                {
                    return fn;
                }
            }
        }

        if (clean.Contains('.')) return clean;
        if (clean.Contains("Reklam", StringComparison.OrdinalIgnoreCase))
            return clean + ".png";
        return clean + ".mov";
    }

    private static string GetStr(JsonElement el, string name, string fallback = "") =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

    private static string GetStrOrNum(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        };
    }

    private static bool GetBool(JsonElement el, string name, bool fallback) =>
        el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : fallback;

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt32(out int n) ? n : fallback;

    private static long GetLong(JsonElement el, string name, long fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt64(out long n) ? n : fallback;

    private static double GetDouble(JsonElement el, string name, double fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetDouble(out double d) ? d : fallback;

    private static (long InFrame, long OutFrame) ExtractTrimFrames(JsonElement it)
    {
        long inF = 0;
        long outF = -1;

        long rawIn = GetLong(it, "inFrame", GetLong(it, "trimInFrames", GetLong(it, "markInFrames", 0)));
        long rawOut = GetLong(it, "outFrame", GetLong(it, "trimOutFrames", GetLong(it, "markOutFrames", -1)));
        if (rawIn > 0) inF = rawIn;
        if (rawOut > 0) outF = rawOut;

        if (inF == 0)
        {
            long inSec = GetLong(it, "trimInSec", GetLong(it, "markInSec", 0));
            if (inSec > 0) inF = inSec * 25L;
            else
            {
                long inMs = GetLong(it, "trimInMs", GetLong(it, "markIn", 0));
                if (inMs > 0) inF = (inMs * 25L) / 1000L;
            }
        }
        if (outF < 0)
        {
            long outSec = GetLong(it, "trimOutSec", GetLong(it, "markOutSec", -1));
            if (outSec > 0) outF = outSec * 25L;
            else
            {
                long outMs = GetLong(it, "trimOutMs", GetLong(it, "markOut", -1));
                if (outMs > 0) outF = (outMs * 25L) / 1000L;
            }
        }
        return (inF, outF);
    }
}
