using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using BroadcastControlUI.Models;

namespace BroadcastControlUI.Services;

public sealed class ImportedPlaylistEntry
{
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long DurationFrames { get; set; }
    public string LogoFile { get; set; } = "";
    public string Category { get; set; } = "";
    public bool Loop { get; set; }
    public bool IsLive { get; set; }
}

public static class PlaylistFileService
{
    public static List<ImportedPlaylistEntry> LoadFromFile(string path, string clipsDirectory)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".json") return LoadJson(path);
        if (ext is ".xml" or ".lpl" or ".xpl" or ".cpl") return LoadXml(path, clipsDirectory);
        return LoadTextOrM3uOrCsv(path, clipsDirectory);
    }

    private static List<ImportedPlaylistEntry> LoadJson(string path)
    {
        var list = new List<ImportedPlaylistEntry>();
        string text = File.ReadAllText(path, Encoding.UTF8);
        using var doc = JsonDocument.Parse(text);
        JsonElement arr = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement
            : (doc.RootElement.TryGetProperty("items", out var itEl) ? itEl : default);

        if (arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            string type = el.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "CLIP") : "CLIP";
            string title = el.TryGetProperty("title", out var tiEl) ? (tiEl.GetString() ?? "") : "";
            string fp = el.TryGetProperty("file_path", out var fEl) ? (fEl.GetString() ?? "") : "";
            long dur = el.TryGetProperty("duration_frames", out var dEl) ? dEl.GetInt64() : 0;
            string logo = el.TryGetProperty("logo_file", out var lEl) ? (lEl.GetString() ?? "") : "";
            string cat = el.TryGetProperty("category", out var cEl) ? (cEl.GetString() ?? "") : "";
            bool loop = el.TryGetProperty("loop", out var lpEl) && lpEl.GetBoolean();

            if (string.IsNullOrWhiteSpace(fp) && !type.Equals("LIVE", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new ImportedPlaylistEntry
            {
                Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(fp) : title,
                FilePath = fp,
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
