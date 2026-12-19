using System.Globalization;

namespace PhotoConsolidator.Core;

public static class Geo
{
    /// <summary>Why coordinates cannot be right on their own, or null.</summary>
    public static string? Problem(double lat, double lon) =>
        !(Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180) ? "Outside the valid range" : Math.Abs(lat) < 0.001 && Math.Abs(lon) < 0.001 ? "Coordinates are 0, 0" : null;

    public static double Km(double lat1, double lon1, double lat2, double lon2)
    {
        static double R(double d) => d * Math.PI / 180;
        double a = Math.Pow(Math.Sin(R(lat2 - lat1) / 2), 2) + Math.Cos(R(lat1)) * Math.Cos(R(lat2)) * Math.Pow(Math.Sin(R(lon2 - lon1) / 2), 2);
        return 6371.0088 * 2 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Kilometers or miles, as set in Windows.</summary>
    public static bool Metric { get; set; } = RegionInfo.CurrentRegion.IsMetric;
    public static string Distance(double km) { double v = Metric ? km : km / 1.609344; return v.ToString(v >= 10 ? "N0" : "0.#", CultureInfo.CurrentCulture) + (Metric ? " km" : " miles"); }

    /// <summary>Photos within a distance of a point, and the rest. Photos without a location are in neither.</summary>
    public static (List<FileRecord> Inside, List<FileRecord> Outside) Split(IEnumerable<FileRecord> files, double lat, double lon, double km)
    {
        var both = files.Where(f => f.Info is { HasGps: true }).ToLookup(f => Km(lat, lon, f.Info!.Latitude!.Value, f.Info.Longitude!.Value) <= km);
        return (both[true].ToList(), both[false].ToList());
    }

    /// <summary>Points on the edge of a circle on the ground.</summary>
    public static IEnumerable<(double Lat, double Lon)> Ring(double lat, double lon, double km, int count)
    {
        double d = km / 6371.0088, la = lat * Math.PI / 180;
        for (int i = 0; i < count; i++)
        {
            double b = 2 * Math.PI * i / count, y = Math.Asin(Math.Sin(la) * Math.Cos(d) + Math.Cos(la) * Math.Sin(d) * Math.Cos(b));
            double x = Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(la), Math.Cos(d) - Math.Sin(la) * Math.Sin(y));
            yield return (y * 180 / Math.PI, (lon + x * 180 / Math.PI + 540) % 360 - 180);
        }
    }

    static double Km(FileRecord a, FileRecord b) => Km(a.Info!.Latitude!.Value, a.Info.Longitude!.Value, b.Info!.Latitude!.Value, b.Info.Longitude!.Value);

    /// <summary>Only dates recorded by a camera or set by the user say anything about where a photo can have been taken.</summary>
    static bool HasTime(FileRecord f) => f.Info is { Taken: not null, LowConfidenceDate: false, ApproximateTo: null, TakenFrom: DateSource.Embedded or DateSource.Sidecar };

    public sealed record Flag(FileRecord File, string Reason);

    /// <summary>Photos whose location looks wrong, with the reason. Only flags; never decides.</summary>
    public static List<Flag> FindOutliers(IReadOnlyCollection<FileRecord> files)
    {
        var why = new Dictionary<FileRecord, string>();
        foreach (var f in files) if (f.Info?.GpsProblem is { } p) why[f] = p;
        var good = files.Where(f => f.Info is { HasGps: true }).ToList();

        // Cut the timeline wherever the trip to the next photo was impossible. A short piece between two that fit together is wrong.
        var timeline = good.Where(HasTime).OrderBy(f => f.Info!.Taken).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var pieces = new List<List<FileRecord>>();
        foreach (var f in timeline)
            if (pieces.Count > 0 && Possible(pieces[^1][^1], f)) pieces[^1].Add(f); else pieces.Add([f]);
        for (int i = 1; i < pieces.Count; i++)
        {
            if (i + 1 < pieces.Count && Possible(pieces[i - 1][^1], pieces[i + 1][0]) && pieces[i].Count < pieces[i - 1].Count + pieces[i + 1].Count)
            {
                Blame(pieces[i], pieces[i - 1][^1]);
                pieces[i - 1].AddRange(pieces[i + 1]);
                pieces.RemoveRange(i, 2);
                i--;
            }
        }
        // At the start or end there is only one neighbor, so it must outnumber the odd one clearly.
        if (pieces.Count > 1 && pieces[0].Count * 3 <= pieces[1].Count) { Blame(pieces[0], pieces[1][0]); pieces.RemoveAt(0); }
        if (pieces.Count > 1 && pieces[^1].Count * 3 <= pieces[^2].Count) Blame(pieces[^1], pieces[^2][^1]);

        if (good.Count >= 5)
        {
            double lat = Median(good.Select(f => f.Info!.Latitude!.Value)), lon = Median(good.Select(f => f.Info!.Longitude!.Value));
            var away = good.ToDictionary(f => f, f => Km(lat, lon, f.Info!.Latitude!.Value, f.Info.Longitude!.Value));
            double limit = Math.Max(300, 10 * Median(away.Values));
            // A trip to two cities is normal. Only a few photos far from all the others are suspicious.
            var far = away.Where(a => a.Value > limit).ToList();
            if (far.Count * 5 <= good.Count) foreach (var (f, km) in far) why.TryAdd(f, $"{Distance(km)} from most of the others");
        }
        return why.Select(w => new Flag(w.Key, w.Value)).OrderBy(w => w.File.Info?.Taken).ToList();

        void Blame(List<FileRecord> piece, FileRecord neighbor)
        {
            foreach (var f in piece)
            {
                var t = (f.Info!.Taken!.Value - neighbor.Info!.Taken!.Value).Duration();
                why.TryAdd(f, $"{Distance(Km(f, neighbor))} away from a photo taken {(t.TotalHours >= 48 ? $"{t.TotalDays:F0} days" : t.TotalMinutes >= 90 ? $"{t.TotalHours:F0} hours" : $"{Math.Max(1, t.TotalMinutes):F0} min")} apart");
            }
        }

        static bool Possible(FileRecord a, FileRecord b)
        {
            double km = Km(a, b);
            if (km < 50) return true;
            // Photos carry local time, so flying west can look faster than it was: allow an hour for every 15 degrees.
            double turn = Math.Abs(a.Info!.Longitude!.Value - b.Info!.Longitude!.Value);
            double hours = Math.Abs((b.Info.Taken!.Value - a.Info.Taken!.Value).TotalHours) + Math.Min(turn, 360 - turn) / 15;
            return km / Math.Max(hours, 0.01) <= 1000;
        }
        static double Median(IEnumerable<double> v) { var s = v.Order().ToList(); return s[s.Count / 2]; }
    }

    public sealed record Suggestion(FileRecord File, FileRecord From, TimeSpan Apart);

    /// <summary>For photos without a location: the nearest one in time that has one.</summary>
    public static List<Suggestion> Suggest(IEnumerable<FileRecord> without, IEnumerable<FileRecord> candidates, TimeSpan limit)
    {
        var with = candidates.Where(f => f.Info is { HasGps: true } && HasTime(f)).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).OrderBy(f => f.Info!.Taken).ToList();
        var times = with.Select(f => f.Info!.Taken!.Value).ToList();
        var found = new List<Suggestion>();
        foreach (var f in without.Where(f => f.Info is { HasGps: false } && HasTime(f)))
        {
            int at = times.BinarySearch(f.Info!.Taken!.Value);
            if (at < 0) at = ~at;
            var best = new[] { at - 1, at }.Where(i => i >= 0 && i < with.Count).Select(i => new Suggestion(f, with[i], (times[i] - f.Info.Taken.Value).Duration())).MinBy(s => s.Apart);
            if (best is not null && best.Apart <= limit) found.Add(best);
        }
        return found;
    }
}
