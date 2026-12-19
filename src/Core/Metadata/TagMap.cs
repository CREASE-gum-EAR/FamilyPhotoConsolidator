using System.Globalization;

namespace PhotoConsolidator.Core;

/// <summary>Where a file's tags can be kept.</summary>
public enum TagHome { File, Sidecar, NeedsUpgrade, Nowhere }

/// <summary>One value that will change, as shown in the dry run. A null New means the tag is removed.</summary>
public sealed record FieldChange(TagField Field, string? Old, string? New)
{
    /// <summary>UTC offset that belongs to a new date.</summary>
    public TimeSpan? Offset { get; init; }
    /// <summary>The clock time is made up or was changed as a whole, so fractions of a second no longer mean anything.</summary>
    public bool DropFractions { get; init; }
}

/// <summary>A change to one tag by its exact name, such as "ExifIFD:UserComment", for tags without a field of their own.</summary>
public sealed record RawChange(string Tag, string? Old, string? New);

/// <summary>Everything the executor needs to make an edit. Built during the dry run; nothing is decided later.</summary>
public sealed record FilePart(string Path, long Size, DateTime ModifiedUtc);

public sealed record EditPayload(string[] Args, Dictionary<TagField, string?> Expect)
{
    public DateTime? FileTimeUtc { get; init; }
    public string? Container { get; init; }
    /// <summary>For a DVD image: which film in it.</summary>
    public int Film { get; init; }
    /// <summary>For a film in several parts: all of them as they were during the dry run.</summary>
    public FilePart[]? Parts { get; init; }
    public Dictionary<string, string?>? ExpectRaw { get; init; }
}

/// <summary>Turns a change into the EXIF, IPTC, XMP and QuickTime tags other programs look at, keeping them consistent.</summary>
public static class TagMap
{
    /// <summary>Like <see cref="HomeOf(string)"/>, but a QuickTime movie whose header is compressed needs a new container. Online-only files are not opened.</summary>
    public static TagHome HomeOf(FileRecord f) =>
        HomeOf(f.Path) == TagHome.File && f.Kind == MediaKind.Video && !f.OnlineOnly && Containers.HasCompressedHeader(f.Path) ? TagHome.NeedsUpgrade : HomeOf(f.Path);

    public static TagHome HomeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".heic" or ".heif" or ".tif" or ".tiff" or ".png" or ".webp" or ".dng" => TagHome.File,
        ".mp4" or ".mov" or ".m4v" or ".3gp" => TagHome.File,
        ".xmp" => TagHome.File,
        ".avi" or ".mts" or ".m2ts" or ".mkv" or ".wmv" or ".mpg" or ".mpeg" => TagHome.NeedsUpgrade,
        ".vob" or ".iso" => TagHome.Sidecar, // Upgrade container makes one new video of the whole film; its parts are not turned into new files one by one
        _ => FileTypes.KindOf(path) == MediaKind.Raw ? TagHome.Sidecar : TagHome.Nowhere
    };

    // ---- tags edited by their exact name ----

    static readonly Dictionary<string, TagField> Owned = new(StringComparer.OrdinalIgnoreCase)
    {
        ["XMP-dc:Title"] = TagField.Title, ["ItemList:Title"] = TagField.Title, ["IFD0:XPTitle"] = TagField.Title, ["IPTC:ObjectName"] = TagField.Title,
        ["XMP-dc:Description"] = TagField.Caption, ["ItemList:Description"] = TagField.Caption, ["IFD0:ImageDescription"] = TagField.Caption, ["IPTC:Caption-Abstract"] = TagField.Caption,
        ["XMP-dc:Creator"] = TagField.Artist, ["ItemList:Artist"] = TagField.Artist, ["IFD0:Artist"] = TagField.Artist, ["IPTC:By-line"] = TagField.Artist,
        ["XMP-dc:Rights"] = TagField.Copyright, ["ItemList:Copyright"] = TagField.Copyright, ["IFD0:Copyright"] = TagField.Copyright, ["IPTC:CopyrightNotice"] = TagField.Copyright,
        ["IFD0:Make"] = TagField.Make, ["Keys:Make"] = TagField.Make, ["XMP-tiff:Make"] = TagField.Make, ["IFD0:Model"] = TagField.Model, ["Keys:Model"] = TagField.Model, ["XMP-tiff:Model"] = TagField.Model,
        ["XMP-xmp:Rating"] = TagField.Rating, ["IFD0:Rating"] = TagField.Rating,
        ["XMP-dc:Subject"] = TagField.Keywords, ["IPTC:Keywords"] = TagField.Keywords, ["IFD0:XPKeywords"] = TagField.Keywords,
        ["ExifIFD:DateTimeOriginal"] = TagField.Taken, ["ExifIFD:CreateDate"] = TagField.Taken, ["ExifIFD:OffsetTimeOriginal"] = TagField.Taken, ["ExifIFD:OffsetTimeDigitized"] = TagField.Taken,
        ["ExifIFD:SubSecTimeOriginal"] = TagField.Taken, ["ExifIFD:SubSecTimeDigitized"] = TagField.Taken, ["XMP-photoshop:DateCreated"] = TagField.Taken, ["XMP-exif:DateTimeOriginal"] = TagField.Taken,
        ["IPTC:DateCreated"] = TagField.Taken, ["IPTC:TimeCreated"] = TagField.Taken, ["Keys:CreationDate"] = TagField.Taken,
        ["GPS:GPSLatitude"] = TagField.Gps, ["GPS:GPSLatitudeRef"] = TagField.Gps, ["GPS:GPSLongitude"] = TagField.Gps, ["GPS:GPSLongitudeRef"] = TagField.Gps, ["XMP-exif:GPSLatitude"] = TagField.Gps,
        ["XMP-exif:GPSLongitude"] = TagField.Gps, ["Keys:GPSCoordinates"] = TagField.Gps, ["UserData:GPSCoordinates"] = TagField.Gps, ["ItemList:GPSCoordinates"] = TagField.Gps
    };

    // Only groups the app can read back afterwards. Others could rename or damage the file.
    static readonly string[] PhotoGroups = ["IFD0", "ExifIFD", "InteropIFD", "GPS", "IPTC"], VideoGroups = ["Keys", "ItemList", "UserData"];

    /// <summary>Why a tag cannot be changed by name, or null when it can.</summary>
    public static string? RawProblem(string tag, string? value = null)
    {
        var p = tag.Split(':');
        if (p.Length != 2 || p[0].Length == 0 || p[1].Length == 0 || !tag.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_') || !char.IsAsciiLetter(p[0][0]) || !char.IsAsciiLetterOrDigit(p[1][0])) return "Enter the group and the name, such as XMP-dc:Source";
        bool xmp = p[0].StartsWith("XMP-", StringComparison.OrdinalIgnoreCase);
        if (!xmp && !PhotoGroups.Concat(VideoGroups).Contains(p[0], StringComparer.OrdinalIgnoreCase)) return "This describes the file itself and cannot be changed";
        if (p[0].Equals("XMP-fpc", StringComparison.OrdinalIgnoreCase)) return "This app keeps its own notes here";
        if (Owned.TryGetValue(tag, out var f)) return f switch { TagField.Taken => "Use Date in the toolbar, which keeps all dates consistent", TagField.Gps => "Use Map in the toolbar, which keeps all location tags consistent", _ => "Use the field at the top, which keeps all versions of this tag consistent" };
        // These tell programs how to unpack the picture.
        if (p[1].EndsWith("Offset", StringComparison.OrdinalIgnoreCase) || p[1].EndsWith("Offsets", StringComparison.OrdinalIgnoreCase) || p[1].EndsWith("ByteCounts", StringComparison.OrdinalIgnoreCase) || p[1].StartsWith("Tile", StringComparison.OrdinalIgnoreCase)
            || new[] { "ImageWidth", "ImageHeight", "BitsPerSample", "Compression", "PhotometricInterpretation", "SamplesPerPixel", "RowsPerStrip", "PlanarConfiguration", "SampleFormat", "Predictor", "FillOrder", "ColorMap", "ExtraSamples", "SubfileType", "InteropVersion", "YCbCrSubSampling", "YCbCrPositioning", "YCbCrCoefficients", "ReferenceBlackWhite", "PageNumber", "InteropIndex", "ExifVersion", "FlashpixVersion", "GPSVersionID", "ApplicationRecordVersion", "CodedCharacterSet" }.Contains(p[1], StringComparer.OrdinalIgnoreCase))
            return "This belongs to how the picture is stored and cannot be changed";
        if (value?.StartsWith("(Binary data", StringComparison.Ordinal) == true) return "This is not text";
        return Tools.ExifTool.Writable.Contains(p[1].Split('-')[0]) || Tools.ExifTool.Writable.Contains(p[1]) ? null : "This tag cannot be written";
    }

    /// <summary>Can this type of file store the tag?</summary>
    public static bool CanHold(string path, string tag)
    {
        var group = tag.Split(':')[0];
        if (group.StartsWith("XMP-", StringComparison.OrdinalIgnoreCase)) return true;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".xmp") return false;
        if (FileTypes.KindOf(path) == MediaKind.Video) return VideoGroups.Contains(group, StringComparer.OrdinalIgnoreCase);
        return PhotoGroups.Contains(group, StringComparer.OrdinalIgnoreCase) && (!group.Equals("IPTC", StringComparison.OrdinalIgnoreCase) || ext is ".jpg" or ".jpeg" or ".jpe" or ".tif" or ".tiff" or ".dng");
    }

    public static IEnumerable<string> RawArgs(RawChange c)
    {
        // A tag that held several values gets several again.
        var many = c.New is not null && c.Old?.Contains("; ") == true ? c.New.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [c.New ?? ""];
        return many.Select(v => $"-{c.Tag}={v}");
    }

    public static bool SameRaw(string? want, string? got)
    {
        if (string.IsNullOrWhiteSpace(want) || string.IsNullOrWhiteSpace(got)) return string.IsNullOrWhiteSpace(want) == string.IsNullOrWhiteSpace(got);
        if (Same(TagField.Title, want, got)) return true;
        return double.TryParse(want, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(got, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && Math.Abs(a - b) <= Math.Max(1e-6, Math.Abs(a) * 1e-4);
    }

    public static string GpsText(double lat, double lon) => string.Create(CultureInfo.InvariantCulture, $"{lat:F6}, {lon:F6}");
    public static (double Lat, double Lon)? ParseGps(string? s)
    {
        var p = s?.Split(',');
        return p is { Length: 2 } && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            && Math.Abs(a) <= 90 && Math.Abs(b) <= 180 ? (a, b) : null;
    }

    public const string DateFormat = "yyyy:MM:dd HH:mm:ss";
    public static string DateText(DateTime d) => d.ToString(DateFormat, CultureInfo.InvariantCulture);
    public static DateTime? ParseDate(string? s) => DateTime.TryParseExact(s, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    static string OffsetText(TimeSpan o) => (o < TimeSpan.Zero ? "-" : "+") + o.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    public static string[] SplitKeywords(string? s) => (s ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <param name="path">The file the tags go into; its extension decides which standards apply.</param>
    public static List<string> Args(string path, TagState now, IEnumerable<FieldChange> changes)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        bool video = FileTypes.KindOf(path) == MediaKind.Video, sidecar = ext == ".xmp", photo = !video && !sidecar;
        bool iptc = photo && now.Has("IPTC:");
        var a = new List<string>();
        void Set(string tag, string? v) => a.Add($"-{tag}={v}");

        foreach (var c in changes)
        {
            var v = c.New;
            switch (c.Field)
            {
                case TagField.Title:
                    Set("XMP-dc:Title", v);
                    if (video) Set("ItemList:Title", v);
                    if (photo) Set("IFD0:XPTitle", v);
                    if (iptc) Set("IPTC:ObjectName", v);
                    break;
                case TagField.Caption:
                    Set("XMP-dc:Description", v);
                    if (video) Set("ItemList:Description", v);
                    if (photo) Set("IFD0:ImageDescription", v);
                    if (iptc) Set("IPTC:Caption-Abstract", v);
                    break;
                case TagField.Artist:
                    Set("XMP-dc:Creator", v);
                    if (video) Set("ItemList:Artist", v);
                    if (photo) Set("IFD0:Artist", v);
                    if (iptc) Set("IPTC:By-line", v);
                    break;
                case TagField.Copyright:
                    Set("XMP-dc:Rights", v);
                    if (video) Set("ItemList:Copyright", v);
                    if (photo) Set("IFD0:Copyright", v);
                    if (iptc) Set("IPTC:CopyrightNotice", v);
                    break;
                case TagField.Make or TagField.Model:
                    Set((photo ? "IFD0:" : video ? "Keys:" : "XMP-tiff:") + c.Field, v);
                    break;
                case TagField.Rating:
                    Set("XMP-xmp:Rating", v);
                    if (photo) Set("IFD0:Rating", v);
                    break;
                case TagField.Keywords:
                    var words = SplitKeywords(v);
                    void List(string tag) { if (words.Length == 0) Set(tag, null); else foreach (var w in words) Set(tag, w); }
                    List("XMP-dc:Subject");
                    if (iptc) List("IPTC:Keywords");
                    if (photo && now.One("IFD0:XPKeywords") is not null) Set("IFD0:XPKeywords", words.Length == 0 ? null : string.Join(';', words));
                    break;
                case TagField.Gps:
                    var g = ParseGps(v);
                    if (photo)
                    {
                        if (g is null) { Set("GPS:all", null); Set("XMP-exif:GPSLatitude", null); Set("XMP-exif:GPSLongitude", null); }
                        else
                        {
                            Set("GPS:GPSLatitude", Num(Math.Abs(g.Value.Lat))); Set("GPS:GPSLatitudeRef", g.Value.Lat < 0 ? "S" : "N");
                            Set("GPS:GPSLongitude", Num(Math.Abs(g.Value.Lon))); Set("GPS:GPSLongitudeRef", g.Value.Lon < 0 ? "W" : "E");
                            if (now.Has("XMP-exif:GPS")) { Set("XMP-exif:GPSLatitude", Num(g.Value.Lat)); Set("XMP-exif:GPSLongitude", Num(g.Value.Lon)); }
                        }
                    }
                    else if (video)
                    {
                        var text = g is null ? null : string.Create(CultureInfo.InvariantCulture, $"{g.Value.Lat:+00.000000;-00.000000}{g.Value.Lon:+000.000000;-000.000000}/");
                        Set("Keys:GPSCoordinates", text);
                        Set("UserData:GPSCoordinates", text);
                        if (g is null) Set("ItemList:GPSCoordinates", null);
                    }
                    else { Set("XMP-exif:GPSLatitude", g is null ? null : Num(g.Value.Lat)); Set("XMP-exif:GPSLongitude", g is null ? null : Num(g.Value.Lon)); }
                    break;
                case TagField.Taken when ParseDate(v) is { } d:
                    var offset = c.Offset ?? TimeSpan.Zero;
                    var full = v + OffsetText(offset);
                    Set("XMP-fpc:DateConfirmed", "true");
                    Set("XMP-photoshop:DateCreated", full);
                    if (photo)
                    {
                        Set("ExifIFD:DateTimeOriginal", v); Set("ExifIFD:CreateDate", v);
                        Set("ExifIFD:OffsetTimeOriginal", OffsetText(offset)); Set("ExifIFD:OffsetTimeDigitized", OffsetText(offset));
                        if (c.DropFractions) { Set("ExifIFD:SubSecTimeOriginal", null); Set("ExifIFD:SubSecTimeDigitized", null); }
                        if (now.Has("XMP-exif:DateTimeOriginal")) Set("XMP-exif:DateTimeOriginal", full);
                        if (iptc) { Set("IPTC:DateCreated", v![..10]); Set("IPTC:TimeCreated", v[11..] + OffsetText(offset)); }
                    }
                    else if (video)
                    {
                        // The standard date is meant to be UTC; the second one carries the local time and its offset.
                        var utc = DateText(d - offset);
                        foreach (var t in new[] { "QuickTime:CreateDate", "QuickTime:ModifyDate", "QuickTime:TrackCreateDate", "QuickTime:TrackModifyDate", "QuickTime:MediaCreateDate", "QuickTime:MediaModifyDate" })
                            Set(t, d - offset < new DateTime(1904, 1, 2) ? "0000:00:00 00:00:00" : utc);
                        Set("Keys:CreationDate", full);
                    }
                    else Set("XMP-exif:DateTimeOriginal", full);
                    break;
            }
        }
        // Plain numbers in, plain numbers out: ratings and coordinates are not to be read as text.
        a.Insert(0, "-n");
        return a;
        static string Num(double x) => x.ToString("F8", CultureInfo.InvariantCulture);
    }

    /// <summary>Did the file really take the value? Compared after writing, before the original is replaced.</summary>
    public static bool Same(TagField f, string? want, string? got)
    {
        if (string.IsNullOrWhiteSpace(want)) return string.IsNullOrWhiteSpace(got);
        if (got is null) return false;
        return f switch
        {
            TagField.Gps => ParseGps(want) is { } a && ParseGps(got) is { } b && Math.Abs(a.Lat - b.Lat) < 0.00002 && Math.Abs(a.Lon - b.Lon) < 0.00002,
            TagField.Keywords => SplitKeywords(want).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(SplitKeywords(got)),
            _ => Clean(want) == Clean(got)
        };
        static string Clean(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }
}
