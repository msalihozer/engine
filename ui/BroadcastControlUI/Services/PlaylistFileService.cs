using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BroadcastControlUI.Models;

namespace BroadcastControlUI.Services;

public sealed class ImportedPlaylistEntry
{
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long InFrame { get; set; }
    public long OutFrame { get; set; } = -1;
    public long DurationFrames { get; set; }
    public string LogoFile { get; set; } = "";
    public string Category { get; set; } = "";
    public bool Loop { get; set; }
    public bool IsLive { get; set; }
    public bool HasExplicitLogoSchedule { get; set; }
}

public static class PlaylistFileService
{
    public static List<ImportedPlaylistEntry> LoadFromFile(
        string path,
        string clipsDirectory,
        IEnumerable<string>? availableLogoFiles = null)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".json") return LoadJsonOrManifest(path, clipsDirectory, availableLogoFiles);
        if (ext == ".lpl")
        {
            string head = ReadTrimmedStart(path);
            if (head.StartsWith("[") || head.StartsWith("{"))
                return LoadLiberoLplJson(path, clipsDirectory, availableLogoFiles);
            return LoadXml(path, clipsDirectory);
        }
        if (ext is ".xml" or ".xpl" or ".cpl") return LoadXml(path, clipsDirectory);
        if (ext == ".csv")
        {
            var csvRes = DailyManifestLoader.ParseCsvFile(path, DateTime.Today, "Semerkand_HD", availableLogoFiles);
            if (csvRes.Ok && csvRes.Items.Count > 0)
            {
                return csvRes.Items.Select(r => new ImportedPlaylistEntry
                {
                    Title = r.Title,
                    FilePath = Path.Combine(clipsDirectory, r.TargetFileName),
                    InFrame = r.InFrame,
                    OutFrame = r.OutFrame,
                    DurationFrames = r.DurationSec * 25L,
                    LogoFile = r.ResolvedLogoFile,
                    Category = r.Category,
                    Loop = false,
                    IsLive = false
                }).ToList();
            }
        }
        return LoadTextOrM3uOrCsv(path, clipsDirectory);
    }

    private static string ReadTrimmedStart(string path)
    {
        using var sr = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        char[] buf = new char[256];
        int n = sr.Read(buf, 0, buf.Length);
        return new string(buf, 0, n).TrimStart();
    }

    private static List<ImportedPlaylistEntry> LoadJsonOrManifest(
        string path,
        string clipsDirectory,
        IEnumerable<string>? availableLogoFiles)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        using var doc = JsonDocument.Parse(text);

        // If this is a Semerkand *_manifest.json, parse via DailyManifestLoader to preserve full metadata & order
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("broadcast", out _))
        {
            var mf = DailyManifestLoader.ParseManifestJson(path, DateTime.Today, "Semerkand_HD", availableLogoFiles);
            if (mf.Ok && mf.Items.Count > 0)
            {
                return mf.Items.Select(r => new ImportedPlaylistEntry
                {
                    Title = r.Title,
                    FilePath = Path.Combine(clipsDirectory, r.TargetFileName),
                    InFrame = r.InFrame,
                    OutFrame = r.OutFrame,
                    DurationFrames = r.DurationSec * 25L,
                    LogoFile = r.ResolvedLogoFile,
                    Category = r.Category,
                    Loop = false,
                    IsLive = false
                }).ToList();
            }
        }

        // If this is a JSON array of Libero TPlaylistFileItem objects
        if (doc.RootElement.ValueKind == JsonValueKind.Array &&
            doc.RootElement.GetArrayLength() > 0 &&
            doc.RootElement[0].ValueKind == JsonValueKind.Object &&
            (doc.RootElement[0].TryGetProperty("FileId", out _) || doc.RootElement[0].TryGetProperty("ItemType", out _)))
        {
            return ParseLiberoLplJsonElement(doc.RootElement, clipsDirectory, availableLogoFiles);
        }

        return LoadJson(doc.RootElement);
    }

    private static List<ImportedPlaylistEntry> LoadLiberoLplJson(
        string path,
        string clipsDirectory,
        IEnumerable<string>? availableLogoFiles)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        // Normalize Python-style booleans/None produced by Libero exports (False/True/None)
        text = Regex.Replace(text, @":\s*False\b", ": false");
        text = Regex.Replace(text, @":\s*True\b", ": true");
        text = Regex.Replace(text, @":\s*None\b", ": null");

        using var doc = JsonDocument.Parse(text);
        return ParseLiberoLplJsonElement(doc.RootElement, clipsDirectory, availableLogoFiles);
    }

    private static List<ImportedPlaylistEntry> ParseLiberoLplJsonElement(
        JsonElement root,
        string clipsDirectory,
        IEnumerable<string>? availableLogoFiles)
    {
        var list = new List<ImportedPlaylistEntry>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : (root.TryGetProperty("items", out var itEl) && itEl.ValueKind == JsonValueKind.Array ? itEl : default);
        if (arr.ValueKind != JsonValueKind.Array) return list;

        static string Str(JsonElement el, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    string s = (v.GetString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            return "";
        }

        static long Num(JsonElement el, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (el.TryGetProperty(k, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return (long)Math.Round(d);
                }
            }
            return 0;
        }

        static bool Bool(JsonElement el, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (el.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                    return v.GetBoolean();
            }
            return false;
        }

        bool anyExplicitLogo = false;
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string itemType = Str(el, "ItemType", "Type");
            bool isLive = itemType.Contains("Live", StringComparison.OrdinalIgnoreCase);

            string fileId = Str(el, "FileId", "FileID", "FileName", "Title");
            string title = Str(el, "Title", "FileName", "FileId", "FileID");
            if (!isLive && string.IsNullOrWhiteSpace(fileId)) continue;

            string rawLogo = Str(el, "LogoName", "Logo", "LogoFile");
            string resolvedLogo = string.IsNullOrWhiteSpace(rawLogo)
                ? ""
                : DailyManifestLoader.ResolveLogoFileName(rawLogo, availableLogoFiles);
            if (!string.IsNullOrWhiteSpace(resolvedLogo)) anyExplicitLogo = true;

            long durRaw = Num(el, "Duration");
            if (durRaw <= 0 && el.TryGetProperty("MediaInfoOnServer1", out var mi1) && mi1.ValueKind == JsonValueKind.Object)
                durRaw = Num(mi1, "Duration");
            if (durRaw <= 0 && el.TryGetProperty("MediaInfoOnServer2", out var mi2) && mi2.ValueKind == JsonValueKind.Object)
                durRaw = Num(mi2, "Duration");
            long durFrames = durRaw > 100000 ? (durRaw / 40) : (durRaw > 0 ? durRaw : 0);

            long tc1 = Num(el, "Tc1", "InFrame");
            long tc2 = Num(el, "Tc2", "OutFrame");
            long inF = tc1 > 0 ? tc1 : 0;
            long outF = tc2 > inF ? tc2 : -1;

            string fileName = fileId;
            if (!isLive && !string.IsNullOrEmpty(fileName) && !Path.HasExtension(fileName))
                fileName += ".mxf";
            string fullPath = isLive
                ? ""
                : (Path.IsPathRooted(fileName) ? fileName : Path.Combine(clipsDirectory, Path.GetFileName(fileName)));

            string cat = Str(el, "Category", "FileType");
            if (string.IsNullOrWhiteSpace(cat) && !isLive)
                cat = InferCategoryFromClipName(title, fileName);

            list.Add(new ImportedPlaylistEntry
            {
                Title = string.IsNullOrWhiteSpace(title) ? (isLive ? "CANLI YAYIN (SDI)" : Path.GetFileNameWithoutExtension(fullPath)) : title,
                FilePath = fullPath,
                InFrame = inF,
                OutFrame = outF,
                DurationFrames = durFrames,
                LogoFile = resolvedLogo,
                Category = cat,
                Loop = Bool(el, "Loop"),
                IsLive = isLive
            });
        }

        if (anyExplicitLogo)
        {
            foreach (var item in list)
                item.HasExplicitLogoSchedule = true;
        }
        return list;
    }

    public static string InferCategoryFromClipName(string title, string fileName)
    {
        string s = (string.IsNullOrWhiteSpace(title) ? fileName : title).Trim().ToLowerInvariant();
        if (s.StartsWith("r_") || s.Contains("reklam") || s.Contains("_spot_") || s.Contains("kusak"))
            return "Reklam";
        if (s.Contains("intro") || s.Contains("jenerik") || s.Contains("tanitim") || s.Contains("fragman"))
            return "Tanıtım";
        return "Program";
    }

    private static List<ImportedPlaylistEntry> LoadJson(JsonElement root)
    {
        var list = new List<ImportedPlaylistEntry>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : (root.TryGetProperty("items", out var itEl) ? itEl : default);

        if (arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            string type = el.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "CLIP") : "CLIP";
            string title = el.TryGetProperty("title", out var tiEl) ? (tiEl.GetString() ?? "") : "";
            string fp = el.TryGetProperty("file_path", out var fEl) ? (fEl.GetString() ?? "") : "";
            long inF = el.TryGetProperty("in_frame", out var inEl) ? inEl.GetInt64() : 0;
            long outF = el.TryGetProperty("out_frame", out var outEl) ? outEl.GetInt64() : -1;
            long dur = el.TryGetProperty("duration_frames", out var dEl) ? dEl.GetInt64() : 0;
            string logo = el.TryGetProperty("logo_file", out var lEl) ? (lEl.GetString() ?? "") : "";
            string cat = el.TryGetProperty("category", out var cEl) ? (cEl.GetString() ?? "") : "";
            bool loop = el.TryGetProperty("loop", out var lpEl) && lpEl.GetBoolean();

            if (string.IsNullOrWhiteSpace(fp) && !type.Equals("LIVE", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new ImportedPlaylistEntry
            {
                Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(fp) : title,
                FilePath = fp,
                InFrame = inF,
                OutFrame = outF,
                DurationFrames = dur,
                LogoFile = logo,
                Category = cat,
                Loop = loop,
                IsLive = type.Equals("LIVE", StringComparison.OrdinalIgnoreCase)
            });
        }
        return list;
    }

    private static List<ImportedPlaylistEntry> LoadXml(string path, string clipsDirectory)
    {
        var list = new List<ImportedPlaylistEntry>();
        var doc = XDocument.Load(path);
        var nodes = doc.Descendants().Where(x =>
            x.Name.LocalName.Equals("Item", StringComparison.OrdinalIgnoreCase) ||
            x.Name.LocalName.Equals("Clip", StringComparison.OrdinalIgnoreCase) ||
            x.Name.LocalName.Equals("Event", StringComparison.OrdinalIgnoreCase) ||
            x.Name.LocalName.Equals("PlaylistItem", StringComparison.OrdinalIgnoreCase));

        foreach (var n in nodes)
        {
            string GetField(params string[] names)
            {
                foreach (var name in names)
                {
                    var attr = n.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (attr != null && !string.IsNullOrWhiteSpace(attr.Value)) return attr.Value.Trim();
                    var el = n.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (el != null && !string.IsNullOrWhiteSpace(el.Value)) return el.Value.Trim();
                }
                return "";
            }

            string file = GetField("FilePath", "FileName", "File", "Path", "Source", "MediaPath", "ID", "ClipId");
            string title = GetField("Title", "Name", "ID", "ClipName", "FileName");
            if (string.IsNullOrWhiteSpace(file) && string.IsNullOrWhiteSpace(title)) continue;
            if (string.IsNullOrWhiteSpace(file)) file = title;
            if (!file.EndsWith(".mxf", StringComparison.OrdinalIgnoreCase) && !Path.HasExtension(file))
                file += ".mxf";

            string fullPath = Path.IsPathRooted(file) ? file : Path.Combine(clipsDirectory, Path.GetFileName(file));
            string durStr = GetField("Duration", "DurationTc", "Length", "DurationFrames");
            long durFrames = ParseDurationToFrames(durStr);
            string logo = GetField("Logo", "LogoFile", "SecondaryLogo", "Bug");
            string cat = GetField("Category", "Group", "Type");

            list.Add(new ImportedPlaylistEntry
            {
                Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(fullPath) : title,
                FilePath = fullPath,
                DurationFrames = durFrames,
                LogoFile = logo,
                Category = cat
            });
        }
        return list;
    }

    private static List<ImportedPlaylistEntry> LoadTextOrM3uOrCsv(string path, string clipsDirectory)
    {
        var list = new List<ImportedPlaylistEntry>();
        foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
            if (line.StartsWith("No,", StringComparison.OrdinalIgnoreCase) || line.StartsWith("File,", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = line.Split(new[] { ';', ',', '\t' }, StringSplitOptions.None);
            string file = parts[0].Trim().Trim('"');
            if (string.IsNullOrEmpty(file)) continue;
            if (!Path.HasExtension(file)) file += ".mxf";
            string fullPath = Path.IsPathRooted(file) ? file : Path.Combine(clipsDirectory, Path.GetFileName(file));

            long durFrames = parts.Length > 1 ? ParseDurationToFrames(parts[1].Trim().Trim('"')) : 0;
            string logo = parts.Length > 2 ? parts[2].Trim().Trim('"') : "";
            string cat = parts.Length > 3 ? parts[3].Trim().Trim('"') : "";

            list.Add(new ImportedPlaylistEntry
            {
                Title = Path.GetFileNameWithoutExtension(fullPath),
                FilePath = fullPath,
                DurationFrames = durFrames,
                LogoFile = logo,
                Category = cat
            });
        }
        return list;
    }

    public static void SaveToJson(string path, IEnumerable<PlaylistItemDto> items)
    {
        var payload = new
        {
            saved_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            items = items.Select(i => new
            {
                type = i.Type,
                title = i.Title,
                file_path = i.FilePath,
                in_frame = i.InFrame,
                out_frame = i.OutFrame,
                duration_frames = i.DurationFrames,
                loop = i.Loop,
                logo_file = i.LogoFile,
                category = i.Category
            }).ToList()
        };
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, Encoding.UTF8);
    }

    public static long ParseDurationToFrames(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        if (long.TryParse(s, out long raw))
        {
            // Heuristic: > 100,000 is likely milliseconds (e.g. MAM duration_ms)
            return raw > 100000 ? raw / 40 : raw;
        }
        // HH:MM:SS.FF or HH:MM:SS:FF
        var p = s.Split(new[] { ':', '.', ';' });
        if (p.Length >= 3 &&
            int.TryParse(p[0], out int hh) &&
            int.TryParse(p[1], out int mm) &&
            int.TryParse(p[2], out int ss))
        {
            int ff = (p.Length >= 4 && int.TryParse(p[3], out int f)) ? f : 0;
            return ((hh * 3600L) + (mm * 60L) + ss) * 25L + Math.Clamp(ff, 0, 24);
        }
        return 0;
    }
}
