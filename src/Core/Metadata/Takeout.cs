using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhotoConsolidator.Core;

/// <summary>What Google Photos knows about a photo, from the .json file beside it in a Takeout.</summary>
public sealed record TakeoutDetails(string JsonPath, string? Title, DateTime? Taken, double? Latitude, double? Longitude, string? Description, bool Favorite)
{
    public DateTime? TakenUtc => Taken is { } t ? Zones.ToUtc(t, TimeZoneInfo.Local) : null;
}

public static class Takeout
{
    public static TakeoutDetails? Parse(string jsonPath)
    {
        try
        {
            if (new FileInfo(jsonPath).Length > 2_000_000) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("photoTakenTime", out var ptt)) return null;
            DateTime? taken = null;
            if (ptt.TryGetProperty("timestamp", out var ts) && long.TryParse(ts.GetString(), out var unix))
                taken = Zones.ToLocal(DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime);
            double? lat = null, lon = null;
            foreach (var name in new[] { "geoData", "geoDataExif" })
                if (lat is null && r.TryGetProperty(name, out var g) && g.TryGetProperty("latitude", out var la) && g.TryGetProperty("longitude", out var lo)
                    && (la.GetDouble() != 0 || lo.GetDouble() != 0)) { lat = la.GetDouble(); lon = lo.GetDouble(); }
            return new(jsonPath,
                r.TryGetProperty("title", out var t) ? t.GetString() : null, taken, lat, lon,
                r.TryGetProperty("description", out var d) && d.GetString() is { Length: > 0 } ds ? ds : null,
                r.TryGetProperty("favorited", out var f) && f.ValueKind == JsonValueKind.True);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>
    /// Pairs each photo in one folder with its .json. Google shortens long names, inserts
    /// ".supplemental-metadata" (often cut short), and moves "(1)" to the end.
    /// </summary>
    public static Dictionary<string, string> PairJson(IEnumerable<string> folderFiles)
    {
        var all = folderFiles.ToList();
        var jsons = all.Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToList();
        var byStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var j in jsons) byStem.TryAdd(Canonical(Path.GetFileNameWithoutExtension(j)), j);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (byStem.Count == 0) return result;
        foreach (var p in all)
        {
            if (FileTypes.KindOf(p) is not (MediaKind.Photo or MediaKind.Raw or MediaKind.Video)) continue;
            var name = Path.GetFileName(p);
            if (Find(name) is { } hit || Find(WithoutEdited(name)) is { } hit2 && (hit = hit2) is not null) result[p] = hit;
        }
        return result;

        string? Find(string name)
        {
            // "IMG_1(2).jpg" belongs to "IMG_1.jpg(2).json"
            var m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*)(\(\d+\))(\.[^.]+)$");
            var key = m.Success ? m.Groups[1].Value + m.Groups[3].Value + m.Groups[2].Value : name;
            if (byStem.TryGetValue(key, out var j)) return j;
            // Google limits the whole name to about 46 characters before ".json".
            if (key.Length < 40) return null;
            var hits = byStem.Where(kv => kv.Key.Length >= 40 && key.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            return hits.Count == 1 ? hits[0].Value : null;
        }
    }

    static string Canonical(string stem)
    {
        // "IMG_1.jpg.supplemental-metadata(2)" and cut-short forms such as "IMG_1.jpg.suppl"
        var m = System.Text.RegularExpressions.Regex.Match(stem, @"^(.*\.[A-Za-z0-9]{2,5})\.(s[a-z\-]*)(\(\d+\))?$");
        if (m.Success && "supplemental-metadata".StartsWith(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase))
            return m.Groups[1].Value + m.Groups[3].Value;
        return stem;
    }

    public static bool IsEdited(string path) =>
        Path.GetFileNameWithoutExtension(path).Contains("-edited", StringComparison.OrdinalIgnoreCase);

    static string WithoutEdited(string name) => name.Replace("-edited", "", StringComparison.OrdinalIgnoreCase);
}
