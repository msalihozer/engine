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
    public string LplFileId { get; set; } = "";
    public string TargetFileName { get; set; } = "";
    public string LogoName { get; set; } = "";
    public string ResolvedLogoFile { get; set; } = "";
    public int? MamFileId { get; set; }
    public string PhysicalFileName { get; set; } = "";
    public string SmbHighResPath { get; set; } = "";
    public long ExpectedSizeBytes { get; set; }
    public string Codec { get; set; } = "";
    public string Resolution { get; set; } = "";
    public long InFrame { get; set; }
    public long OutFrame { get; set; } = -1;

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

        if (!string.IsNullOrEmpty(manifestPath))
            return ParseManifestJson(manifestPath, date, channelCode, availableLogoFiles);

        string? lplPath = Directory.GetFiles(folder, "*.lpl")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(lplPath))
            return ParseLplFallback(lplPath, date, channelCode, availableLogoFiles);

        result.Error = $"Klasörde *_manifest.json veya *.lpl dosyası bulunamadı: {folder}";
        return result;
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
                    string physName = "";
                    if (it.TryGetProperty("mam", out var mamEl) && mamEl.ValueKind == JsonValueKind.Object)
                    {
                        int fid = GetInt(mamEl, "fileId", 0);
                        if (fid > 0) mamId = fid;
                        physName = GetStr(mamEl, "physicalFileName");
                    }

                    string smbPath = "";
                    if (it.TryGetProperty("paths", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                    {
                        smbPath = RewriteArchiveIp(GetStr(pEl, "smbHighResUncPath"));
                    }

                    long expSize = 0;
                    string codec = "";
                    string resStr = "";
                    if (it.TryGetProperty("technical", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
                    {
                        expSize = GetLong(tEl, "fileSizeBytes", 0);
                        codec = GetStr(tEl, "codec");
                        int w = GetInt(tEl, "width", 0);
                        int h = GetInt(tEl, "height", 0);
                        if (w > 0 && h > 0) resStr = $"{w}x{h}";
                    }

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
                        LplFileId = lplFileId,
                        TargetFileName = targetFn,
                        LogoName = logoName,
                        ResolvedLogoFile = ResolveLogoFileName(logoName, availableLogoFiles),
                        MamFileId = mamId,
                        PhysicalFileName = physName,
                        SmbHighResPath = smbPath,
                        ExpectedSizeBytes = expSize,
                        Codec = codec,
                        Resolution = resStr,
                        InFrame = inF,
                        OutFrame = outF
                    });
                }
            }

            res.Ok = true;
        }
        catch (Exception ex)
        {
            res.Ok = false;
            res.Error = $"Manifest okuma hatası: {ex.Message}";
        }

        return res;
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
                    seq++;
                    string fid = GetStr(it, "FileID");
                    if (string.IsNullOrWhiteSpace(fid)) fid = GetStr(it, "Title");
                    if (string.IsNullOrWhiteSpace(fid)) continue;
                    string logo = GetStr(it, "Logo");
                    int durSec = (int)Math.Round(GetLong(it, "Duration", 0) / 1000.0);
                    string targetFn = fid.Contains('.') ? fid : fid + ".mxf";

                    res.Items.Add(new DailySyncRow
                    {
                        OrderNo = seq,
                        StartTime = GetStr(it, "StartTime"),
                        DurationSec = durSec,
                        RowType = "PROGRAM",
                        Title = GetStr(it, "Title", fid),
                        LplFileId = fid,
                        TargetFileName = targetFn,
                        LogoName = logo,
                        ResolvedLogoFile = ResolveLogoFileName(logo, availableLogoFiles)
                    });
                }
            }
            res.Ok = true;
        }
        catch (Exception ex)
        {
            res.Ok = false;
            res.Error = $"LPL fallback okuma hatası: {ex.Message}";
        }
        return res;
    }

    public static string RewriteArchiveIp(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\10.34.203.254\", StringComparison.OrdinalIgnoreCase))
            return @"\\172.30.6.70\" + p.Substring(@"\\10.34.203.254\".Length);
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

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt32(out int n) ? n : fallback;

    private static long GetLong(JsonElement el, string name, long fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt64(out long n) ? n : fallback;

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
