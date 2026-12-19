using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Iptc;
using MetadataExtractor.Formats.QuickTime;
using MetadataExtractor.Formats.Xmp;

namespace PhotoConsolidator.Core;

/// <summary>Reads metadata from a file and its sidecars, and decides which capture date to believe.</summary>
public static partial class MetadataReader
{
    public static MediaInfo Read(FileRecord file, TakeoutDetails? takeout = null)
    {
        var info = new MediaInfo();
        DateTime? embedded = null;
        bool sub = false, scanner = false, confirmed = false;
        if (file.IsMedia && !file.OnlineOnly && file.Size > 0)
        {
            try
            {
                if (file.Kind == MediaKind.Video && Tools.HasExifTool) (info, embedded, scanner) = FromVideo(file.Path);
                else (info, embedded, sub, scanner, confirmed) = FromDirectories(ImageMetadataReader.ReadMetadata(file.Path), file.Kind);
            }
            catch (Exception e) when (e is ImageProcessingException or IOException or UnauthorizedAccessException or ArgumentException or FormatException or IndexOutOfRangeException or OverflowException)
            {
                info = info with { Error = e.Message };
            }
            if (info.Width == 0 && file.Kind == MediaKind.Photo)
            {
                var (w, h) = Imaging.TryGetSize(file.Path);
                info = info with { Width = w, Height = h };
            }
            // Windows turns HEIC pictures upright by itself, unlike JPEG, so their size is given as seen and nothing is left to turn.
            if (file.Kind == MediaKind.Photo && FileTypes.TrueExtension(file.Path) is ".heic" or ".heif")
            {
                var (w, h) = Imaging.TryGetSize(file.Path);
                if (w == 0) (w, h) = info.Orientation >= 5 ? (info.Height, info.Width) : (info.Width, info.Height);
                info = info with { Width = w, Height = h, Orientation = 1 };
            }
            info = info with { Damage = Integrity.Damage(file.Path) };
        }
        else if (file.IsMedia && file.Size == 0) info = info with { Error = "Empty file" };

        var side = ReadXmpSidecar(file.Path);
        info = info with { ApproximateTo = ApproximateFrom(info.Keywords.Concat(side?.Keywords ?? [])) };
        if (side is not null)
            info = info with
            {
                Keywords = side.Keywords.Length > 0 ? side.Keywords : info.Keywords,
                Rating = side.Rating ?? info.Rating,
                Title = side.Title ?? info.Title
            };
        if (takeout is { Latitude: not null } && !info.HasGps)
            info = info with { Latitude = takeout.Latitude, Longitude = takeout.Longitude, GpsProblem = null };

        return ResolveDate(info, file, side?.Taken, embedded, sub, scanner && !confirmed, takeout?.Taken, confirmed);
    }

    static MediaInfo ResolveDate(MediaInfo info, FileRecord file, DateTime? sidecar, DateTime? embedded, bool sub, bool scanner, DateTime? takeout, bool confirmed)
    {
        MediaInfo With(DateTime d, DateSource s, bool low = false, bool subSec = false) =>
            info with { Taken = d, TakenFrom = s, LowConfidenceDate = low, HasSubSeconds = subSec };

        if (sidecar is { } sc && IsPlausible(sc)) return With(sc, DateSource.Sidecar);
        // A date the user set with this app is believed even if it looks odd.
        if (confirmed && embedded is { } set) return With(set, DateSource.Embedded, false, sub);
        // A scanner writes the day of scanning, which says little about when the picture was taken.
        if (embedded is { } e && IsPlausible(e) && (!scanner || info.ApproximateTo is not null)) return With(e, DateSource.Embedded, false, sub);
        if (takeout is { } t && IsPlausible(t)) return With(t, DateSource.Takeout);
        if (DateFromName(Path.GetFileNameWithoutExtension(file.Path)) is { } n) return With(n, DateSource.FileName);
        if (DateFromFolder(file.Folder) is { } f) return With(f, DateSource.FolderName);
        if (embedded is { } e2 && IsPlausible(e2)) return With(e2, DateSource.Embedded, true, sub);
        return With(Zones.ToLocal(file.ModifiedUtc), DateSource.FileModified, true);
    }

    static readonly DateTime[] CameraDefaults =
    [
        new(1980, 1, 1), new(1970, 1, 1), new(1904, 1, 1), new(1999, 12, 31), new(2000, 1, 1), new(2001, 1, 1)
    ];

    public static bool IsPlausible(DateTime d) =>
        d.Year >= 1840 && d <= DateTime.Now.AddDays(1) && !CameraDefaults.Contains(d);

    static string? ApproximateFrom(IEnumerable<string> keywords)
    {
        foreach (var k in keywords)
        {
            if (k.Equals("approximate date: year", StringComparison.OrdinalIgnoreCase)) return "year";
            if (k.Equals("approximate date: month", StringComparison.OrdinalIgnoreCase)) return "month";
        }
        return null;
    }

    /// <summary>Videos are read with ExifTool, which knows far more video formats.</summary>
    /// <returns>Details, date, and whether that date is only the day a program saved the file.</returns>
    static (MediaInfo, DateTime?, bool) FromVideo(string path)
    {
        if (Dvd.IsImage(path)) return (Containers.Measure(path) is { Width: > 0 } dvd ? new MediaInfo { Width = dvd.Width, Height = dvd.Height, DurationSeconds = dvd.Seconds, DotShape = dvd.DotShape } : new MediaInfo { Error = "No DVD video was found in this disc image" }, null, false);
        if (!Tools.ExifTool.Read([path]).TryGetValue(Path.GetFullPath(path), out var t)) return (new MediaInfo { Error = "The video could not be read" }, null, false);
        DateTime? taken = null;
        bool saved = false;
        // A date with its own UTC offset is the local time at the scene. The standard one is UTC. Camcorders write local time.
        if (t.One("Keys:CreationDate") is { } k && DateTimeOffset.TryParse(Iso(k), CultureInfo.InvariantCulture, DateTimeStyles.None, out var off)) taken = off.DateTime;
        else if (Exact(t.One("QuickTime:CreateDate")) is { Year: > 1904 } utc) taken = Zones.ToLocal(utc);
        else if (Exact(t.One("H264:DateTimeOriginal", "RIFF:DateTimeOriginal", "ExifIFD:DateTimeOriginal", "Matroska:DateTimeOriginal")) is { } camera) taken = camera;
        // Cameras do not record WMV. Programs such as Movie Maker write the day they exported it, often years later.
        else if (Exact(t.One("ASF:CreationDate")) is { } asf) (taken, saved) = (Zones.ToLocal(asf), true);
        var size = t.One("Composite:ImageSize")?.Split(' ', 'x') ?? [];
        // Phones store upright videos sideways, with a note to turn them. What counts is how the video is seen.
        if (size.Length == 2 && t.Number("Composite:Rotation") is { } turn && Math.Abs(Math.Round(turn / 90) % 2) == 1) size = [size[1], size[0]];
        var bad = t.Gps is { } at ? Geo.Problem(at.Lat, at.Lon) : null;
        double? seconds = t.Number("ASF:Duration") is { } whole ? whole - (t.Number("ASF:Preroll") ?? 0) / 1000 // counts the time for filling the buffer
            : t.Number("Composite:Duration", "QuickTime:Duration", "RIFF:Duration", "Matroska:Duration") ?? (double.TryParse(t.Any("Duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null);
        double dot = t.Number("ASF:AspectRatioX") is { } ax and > 0 && t.Number("ASF:AspectRatioY") is { } ay and > 0 ? ax / ay : 1;
        // ExifTool only estimates the length of MPEG, and can be far off. AVI files can state a rounded frame rate.
        if (Path.GetExtension(path).ToLowerInvariant() is ".mpg" or ".mpeg" or ".vob" or ".avi" && Containers.Measure(path) is { } real) (seconds, dot) = (real.Seconds ?? seconds, real.DotShape);
        // Cameras that record AVI give their name as the software, next to the recording date. Converters write no such date.
        string? make = NullIfEmpty(t.Value(TagField.Make) ?? t.One("Keys:AndroidMake")), model = NullIfEmpty(t.Value(TagField.Model) ?? t.One("Keys:AndroidModel"));
        if (model is null && Exact(t.One("RIFF:DateTimeOriginal")) is not null && NullIfEmpty(t.One("RIFF:Software")?.Trim()) is { } name)
            (make, model) = name.StartsWith("CanonMVI", StringComparison.OrdinalIgnoreCase) ? (make ?? "Canon", null)
                : name.StartsWith("OLYMPUS ", StringComparison.OrdinalIgnoreCase) ? (make ?? "OLYMPUS", name[8..]) : (make, name);
        double? rate = double.TryParse(t.Any("VideoFrameRate") ?? t.Any("FrameRate"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fr) ? fr : null;
        return (new MediaInfo
        {
            Make = make, CameraModel = model, Title = NullIfEmpty(t.Value(TagField.Title) ?? t.One("ASF:Title")),
            Latitude = bad is null ? t.Gps?.Lat : null, Longitude = bad is null ? t.Gps?.Lon : null, GpsProblem = bad, Width = size.Length == 2 && int.TryParse(size[0], out var w) ? w : 0, Height = size.Length == 2 && int.TryParse(size[1], out var h) ? h : 0,
            DurationSeconds = seconds, DotShape = dot is > 0.3 and < 3 ? dot : 1,
            FrameRate = rate, Rating = int.TryParse(t.Value(TagField.Rating), out var r) ? r : null, Keywords = t.Keywords,
            OriginalSha = t.One("XMP-fpc:OriginalSha256"), OriginalSize = long.TryParse(t.One("XMP-fpc:OriginalSize"), out var os) ? os : 0
        }, taken, saved);

        static string Iso(string s) => s.Length >= 19 ? s[..10].Replace(':', '-') + s[10..] : s;
        static DateTime? Exact(string? s) => s is { Length: >= 19 } && TryExifDate(s[..19], out var d) ? d : null;
    }

    static (MediaInfo, DateTime?, bool, bool, bool) FromDirectories(IReadOnlyList<MetadataExtractor.Directory> dirs, MediaKind kind)
    {
        DateTime? taken = null;
        bool sub = false, confirmed = false;
        string? make = null, model = null, lens = null, title = null, software = null;
        double? lat = null, lon = null, duration = null, rate = null;
        int w = 0, h = 0, orientation = 1;
        int? rating = null;
        var keywords = new List<string>();

        var ifd0s = dirs.OfType<ExifIfd0Directory>().ToList();
        foreach (var d in ifd0s)
        {
            make ??= d.GetString(ExifDirectoryBase.TagMake)?.Trim();
            model ??= d.GetString(ExifDirectoryBase.TagModel)?.Trim();
            software ??= d.GetString(ExifDirectoryBase.TagSoftware)?.Trim();
            if (d.TryGetInt32(ExifDirectoryBase.TagOrientation, out var o) && o is >= 1 and <= 8) orientation = o;
            if (d.TryGetInt32(ExifDirectoryBase.TagRating, out var r) && r is > 0 and <= 5) rating = r;
            if (d.GetDescription(ExifDirectoryBase.TagWinKeywords) is { Length: > 0 } wk)
                keywords.AddRange(wk.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        foreach (var d in dirs.OfType<ExifSubIfdDirectory>())
        {
            if (taken is null)
            {
                foreach (var (tag, subTag) in new[] { (ExifDirectoryBase.TagDateTimeOriginal, ExifDirectoryBase.TagSubsecondTimeOriginal), (ExifDirectoryBase.TagDateTimeDigitized, ExifDirectoryBase.TagSubsecondTimeDigitized) })
                {
                    if (!TryExifDate(d.GetString(tag), out var dt)) continue;
                    taken = dt;
                    var ss = d.GetString(subTag)?.Trim();
                    if (!string.IsNullOrEmpty(ss) && double.TryParse("0." + ss, NumberStyles.Float, CultureInfo.InvariantCulture, out var frac))
                    {
                        taken = dt.AddSeconds(frac);
                        sub = true;
                    }
                    break;
                }
            }
            lens ??= d.GetString(ExifDirectoryBase.TagLensModel)?.Trim();
            if (d.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var ew) && d.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var eh) && ew * (long)eh > w * (long)h)
            { w = ew; h = eh; }
        }
        // The real picture size beats the size claimed in EXIF, which editors often leave stale.
        foreach (var d in dirs)
        {
            if (d.Name is "JPEG" or "PNG-IHDR" or "GIF Header" or "BMP Header" or "WebP")
            {
                int? tw = null, th = null;
                foreach (var tag in d.Tags)
                {
                    if (tag.Name == "Image Width" && d.TryGetInt32(tag.Type, out var v)) tw = v;
                    if (tag.Name == "Image Height" && d.TryGetInt32(tag.Type, out var v2)) th = v2;
                }
                if (tw > 0 && th > 0) { w = tw.Value; h = th.Value; break; }
            }
        }

        var gps = dirs.OfType<GpsDirectory>().Select(g => g.GetGeoLocation()).FirstOrDefault(g => g is not null);
        string? badGps = gps is null ? null : Geo.Problem(gps.Latitude, gps.Longitude);
        if (gps is not null && badGps is null) { lat = gps.Latitude; lon = gps.Longitude; }

        foreach (var d in dirs.OfType<IptcDirectory>())
        {
            if (d.GetKeywords() is { } k) keywords.AddRange(k);
            title ??= d.GetString(IptcDirectory.TagObjectName);
        }
        foreach (var d in dirs.OfType<XmpDirectory>())
        {
            var props = d.GetXmpProperties();
            foreach (var (k, v) in props)
            {
                if (k is not null && k.EndsWith(":DateConfirmed", StringComparison.Ordinal)) confirmed = true;
                if (k!.StartsWith("dc:subject[", StringComparison.Ordinal) && !k.Contains('/') && v is not null) keywords.Add(v);
                if (k.StartsWith("dc:title[", StringComparison.Ordinal) && !k.Contains('/')) title ??= v;
                if (k == "xmp:Rating" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r is > 0 and <= 5) rating ??= (int)r;
            }
        }

        title ??= ifd0s.Select(d => d.GetDescription(ExifDirectoryBase.TagWinTitle)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

        if (kind == MediaKind.Video)
        {
            foreach (var d in dirs)
            {
                if (d is QuickTimeMovieHeaderDirectory mh)
                {
                    if (mh.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var c) && c.Year > 1971)
                        taken ??= Zones.ToLocal(c);
                    if (mh.GetObject(QuickTimeMovieHeaderDirectory.TagDuration) is TimeSpan ts) duration = ts.TotalSeconds;
                }
                foreach (var tag in d.Tags)
                {
                    switch (tag.Name)
                    {
                        case "Width" or "Image Width" when d.TryGetInt32(tag.Type, out var v) && v > w: w = v; break;
                        case "Height" or "Image Height" when d.TryGetInt32(tag.Type, out var v) && v > h: h = v; break;
                        case "Make": make ??= tag.Description; break;
                        case "Model": model ??= tag.Description; break;
                        case "Creation Date" when DateTimeOffset.TryParse(d.GetString(tag.Type), CultureInfo.InvariantCulture, DateTimeStyles.None, out var off):
                            taken = off.DateTime; break; // carries its own UTC offset, so it is the local time at the scene
                        case "GPS Location" or "Location" when lat is null && ParseIso6709(d.GetString(tag.Type)) is { } p:
                            (lat, lon) = p; break;
                        case "Frame Rate" when d.TryGetDouble(tag.Type, out var fr): rate = fr; break;
                        case "Duration" when duration is null && TimeSpan.TryParse(tag.Description, CultureInfo.InvariantCulture, out var ts): duration = ts.TotalSeconds; break;
                    }
                }
            }
        }

        var maker = $"{make} {model} {software}";
        bool scanner = ScannerPattern().IsMatch(maker);
        return (new MediaInfo
        {
            Make = NullIfEmpty(make), CameraModel = NullIfEmpty(model), Lens = NullIfEmpty(lens), Title = NullIfEmpty(title),
            Latitude = lat, Longitude = lon, GpsProblem = lat is null ? badGps : null, Width = w, Height = h, Orientation = orientation,
            DurationSeconds = duration, FrameRate = rate, Rating = rating,
            Keywords = keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        }, taken, sub, scanner, confirmed);
    }

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim('\0', ' ');

    static bool TryExifDate(string? s, out DateTime d)
    {
        d = default;
        if (s is null) return false;
        s = s.Trim('\0', ' ');
        return DateTime.TryParseExact(s, ["yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy:MM:dd:HH:mm:ss" /* HP cameras */, "yyyy:MM:dd HH:mm", "yyyy:MM:dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
    }

    static (double, double)? ParseIso6709(string? s)
    {
        if (s is null) return null;
        var m = Iso6709Pattern().Match(s);
        if (!m.Success) return null;
        var a = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var b = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return Math.Abs(a) <= 90 && Math.Abs(b) <= 180 && (a != 0 || b != 0) ? (a, b) : null;
    }

    public static DateTime? DateFromName(string name)
    {
        foreach (Match m in NameDatePattern().Matches(name))
        {
            int G(string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
            try
            {
                bool time = m.Groups["h"].Success && G("h") < 24 && G("mi") < 60 && G("s") < 60;
                var d = new DateTime(G("y"), G("m"), G("d"), time ? G("h") : 0, time ? G("mi") : 0, time ? G("s") : 0);
                if (IsPlausible(d)) return d;
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return null;
    }

    /// <summary>Only a full date counts. "Italy 2014" says the year, not when the picture was taken.</summary>
    static DateTime? DateFromFolder(string folder)
    {
        var name = Path.GetFileName(folder);
        return string.IsNullOrEmpty(name) ? null : DateFromName(name)?.Date;
    }

    sealed record SidecarInfo(DateTime? Taken, string[] Keywords, int? Rating, string? Title);

    static SidecarInfo? ReadXmpSidecar(string path)
    {
        foreach (var candidate in new[] { path + ".xmp", Path.ChangeExtension(path, ".xmp") })
        {
            if (candidate.Equals(path, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate)) continue;
            try
            {
                var fi = new FileInfo(candidate);
                if (fi.Length > 5_000_000 || Scanner.IsOnlineOnly(fi.Attributes)) continue;
                var doc = XDocument.Load(candidate);
                string? Find(string local) =>
                    doc.Descendants().Attributes().FirstOrDefault(a => a.Name.LocalName == local)?.Value ??
                    doc.Descendants().FirstOrDefault(x => x.Name.LocalName == local && !x.HasElements)?.Value;
                DateTime? taken = null;
                if ((Find("DateTimeOriginal") ?? Find("DateCreated")) is { } s &&
                    DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto)) taken = dto.DateTime;
                var keywords = doc.Descendants().Where(x => x.Name.LocalName == "subject").SelectMany(x => x.Descendants())
                    .Where(x => x.Name.LocalName == "li").Select(x => x.Value).ToArray();
                int? rating = int.TryParse(Find("Rating"), out var r) && r is > 0 and <= 5 ? r : null;
                var title = doc.Descendants().Where(x => x.Name.LocalName == "title").SelectMany(x => x.Descendants())
                    .FirstOrDefault(x => x.Name.LocalName == "li")?.Value;
                return new(taken, keywords, rating, title);
            }
            catch (Exception e) when (e is System.Xml.XmlException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    [GeneratedRegex(@"scan|epson (perfection|expression|gt-)|canoscan|coolscan|plustek|opticfilm", RegexOptions.IgnoreCase)]
    private static partial Regex ScannerPattern();

    [GeneratedRegex(@"^([+-]\d{1,2}(?:\.\d+)?)([+-]\d{1,3}(?:\.\d+)?)")]
    private static partial Regex Iso6709Pattern();

    [GeneratedRegex(@"(?<!\d)(?<y>(?:18|19|20)\d\d)(?<sep>[-_. ]?)(?<m>0[1-9]|1[0-2])\k<sep>(?<d>0[1-9]|[12]\d|3[01])(?:(?:[-_. T]|\sat\s){1,3}(?<h>[01]\d|2[0-3])[-_.:h]?(?<mi>[0-5]\d)[-_.:m]?(?<s>[0-5]\d))?(?!\d{5,})")]
    private static partial Regex NameDatePattern();
}
