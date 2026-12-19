using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace PhotoConsolidator.Core;

public sealed record Place(string City, string State, string Country, string CountryCode, double Latitude, double Longitude, int Population, string Plain)
{
    /// <summary>"Portland, Oregon" where states are commonly used, otherwise "Bern, Switzerland".</summary>
    public string Short => $"{City}, {(CountryCode is "US" or "CA" or "AU" && State.Length > 0 ? State : Country)}";
    public override string ToString() => Full;
    public string Full => string.Join(", ", new[] { City, State == City ? "" : State, Country }.Where(s => s.Length > 0));
}

/// <summary>Bundled list of towns (GeoNames). Works without internet.</summary>
public static class Places
{
    static readonly Lazy<(List<Place> All, Dictionary<(int, int), List<Place>> Grid)> _data = new(Read);
    static readonly ConcurrentDictionary<(int, int), Place?> _near = new();

    static string FilePath => Path.Combine(AppContext.BaseDirectory, "tools", "places", "places.tsv.gz");
    /// <summary>False until the list has been loaded, so that the panes never wait for it.</summary>
    public static bool IsReady => _data.IsValueCreated;
    public static void Load() => _ = _data.Value;

    static (List<Place>, Dictionary<(int, int), List<Place>>) Read()
    {
        var all = new List<Place>(190_000);
        var grid = new Dictionary<(int, int), List<Place>>();
        if (!File.Exists(FilePath)) return (all, grid);
        using var r = new StreamReader(new GZipStream(File.OpenRead(FilePath), CompressionMode.Decompress), Encoding.UTF8);
        while (r.ReadLine() is { } line)
        {
            var p = line.Split('\t');
            var place = new Place(p[0], string.Intern(p[2]), string.Intern(p[3]), string.Intern(p[4]), double.Parse(p[5], CultureInfo.InvariantCulture), double.Parse(p[6], CultureInfo.InvariantCulture), int.Parse(p[7], CultureInfo.InvariantCulture), Fold(p[0]));
            all.Add(place);
            var cell = ((int)Math.Floor(place.Latitude), (int)Math.Floor(place.Longitude));
            if (!grid.TryGetValue(cell, out var list)) grid[cell] = list = [];
            list.Add(place);
        }
        return (all, grid);
    }

    /// <summary>Without accents, so that "zurich" finds it with its umlaut.</summary>
    static string Fold(string s) => s.All(char.IsAscii) ? s : string.Concat(s.Normalize(NormalizationForm.FormD).Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark));

    /// <summary>The town a point belongs to, or null when there is none within 100 km, as at sea.</summary>
    public static Place? Near(double lat, double lon)
    {
        if (Geo.Problem(lat, lon) is not null) return null;
        return _near.GetOrAdd(((int)Math.Round(lat * 1000), (int)Math.Round(lon * 1000)), _ => Find(lat, lon));
    }

    static Place? Find(double lat, double lon)
    {
        var grid = _data.Value.Grid;
        int wide = (int)Math.Min(180, Math.Ceiling(1 / Math.Max(0.006, Math.Cos(lat * Math.PI / 180))));
        Place? nearest = null, inside = null;
        double nearestKm = 100, insideShare = 1;
        for (int y = (int)Math.Floor(lat) - 1; y <= (int)Math.Floor(lat) + 1; y++)
            for (int dx = -wide; dx <= wide; dx++)
            {
                int x = (int)Math.Floor(lon) + dx;
                x = x < -180 ? x + 360 : x >= 180 ? x - 360 : x;
                if (!grid.TryGetValue((y, x), out var list)) continue;
                foreach (var p in list)
                {
                    double km = Geo.Km(lat, lon, p.Latitude, p.Longitude);
                    if (km < nearestKm) (nearest, nearestKm) = (p, km);
                    // A big city reaches far beyond its center point, so it wins over a village that happens to be closer.
                    double share = km / Math.Max(1, 0.09 * Math.Sqrt(p.Population / 1000.0));
                    if (share < insideShare) (inside, insideShare) = (p, share);
                }
            }
        return inside ?? nearest;
    }

    public static List<Place> Search(string text, int max = 12)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Length < 2) return [];
        parts[0] = Fold(parts[0]);
        return _data.Value.All.Where(p => Has(p, parts[0]) && parts.Skip(1).All(w => Starts(p.State, w) || Starts(p.Country, w) || p.CountryCode.Equals(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(p => Same(p.City, parts[0]) || Same(p.Plain, parts[0])).ThenByDescending(p => p.Population).Take(max).ToList();
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        static bool Starts(string a, string b) => a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
        static bool Has(Place p, string w) => Starts(p.City, w) || Starts(p.Plain, w) || p.Plain.Contains(" " + w, StringComparison.OrdinalIgnoreCase);
    }
}
