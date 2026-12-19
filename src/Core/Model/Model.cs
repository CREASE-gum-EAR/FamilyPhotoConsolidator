namespace PhotoConsolidator.Core;

public enum MediaKind { Photo, Raw, Video, Sidecar, Other }

public enum DateSource { None, Sidecar, Embedded, Takeout, FileName, FolderName, FileModified }

/// <summary>Metadata read from a file. Immutable so it can be cached and shared between threads.</summary>
public sealed record MediaInfo
{
    public DateTime? Taken { get; init; }
    public bool HasSubSeconds { get; init; }
    public DateSource TakenFrom { get; init; }
    /// <summary>True when the date is only a guess (file modified time, scanner date).</summary>
    public bool LowConfidenceDate { get; init; }
    /// <summary>"year" or "month" when the user only knows the date approximately.</summary>
    public string? ApproximateTo { get; init; }
    public string? Make { get; init; }
    public string? CameraModel { get; init; }
    public string? Lens { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    /// <summary>Set when the file has coordinates that cannot be right, such as 0, 0. They are then not used.</summary>
    public string? GpsProblem { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Orientation { get; init; } = 1;
    /// <summary>Width of one dot compared to its height. Old video formats store wide or narrow dots, so 720 x 480 can be shown as 4:3 or 16:9.</summary>
    public double DotShape { get; init; } = 1;
    public double? DurationSeconds { get; init; }
    public double? FrameRate { get; init; }
    public int? Rating { get; init; }
    public string[] Keywords { get; init; } = [];
    public string? Title { get; init; }
    /// <summary>SHA-256 and size of the file this video was upgraded from.</summary>
    public string? OriginalSha { get; init; }
    public long OriginalSize { get; init; }
    public string? Error { get; init; }
    /// <summary>Set when the picture or video itself is incomplete, such as a copy that was cut off.</summary>
    public string? Damage { get; init; }

    public bool HasGps => Latitude is not null && Longitude is not null;
    public double MegaPixels => Width * (double)Height / 1_000_000;

    public string? Camera
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CameraModel)) return string.IsNullOrWhiteSpace(Make) ? null : Make;
            if (string.IsNullOrWhiteSpace(Make) || CameraModel.StartsWith(Make.Split(' ')[0], StringComparison.OrdinalIgnoreCase)) return CameraModel;
            return $"{Make} {CameraModel}";
        }
    }
}

/// <summary>A file as seen at one moment. Size and modified time identify whether it has changed since.</summary>
public sealed class FileRecord
{
    public required string Path { get; init; }
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public DateTime CreatedUtc { get; init; }
    public MediaKind Kind { get; init; }
    /// <summary>Online-only file (OneDrive and similar). Reading it would trigger a download.</summary>
    public bool OnlineOnly { get; init; }

    public MediaInfo? Info { get; set; }
    public string? Sha256 { get; set; }
    public string? ImageHash { get; set; }
    /// <summary>Bytes of picture data, from the layout alone; -1 where picture and tags cannot be separated. See <see cref="Hashing.PictureLength"/>.</summary>
    public long? PictureLength { get; set; }
    public VisualPrint? Visual { get; set; }

    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public bool IsMedia => Kind is MediaKind.Photo or MediaKind.Raw or MediaKind.Video;
    public override string ToString() => Path;
}

/// <summary>Short fingerprint of how a picture looks, plus overall color used to spot edited versions.</summary>
public sealed record VisualPrint(byte[] Hash, double Contrast, double MeanR, double MeanG, double MeanB, double Saturation)
{
    /// <summary>For videos: a fingerprint of several moments, filled in only when two videos need comparing.</summary>
    public byte[][]? Frames { get; init; }
    /// <summary>The length in seconds those moments were counted from.</summary>
    public double FramesFor { get; init; }
}

public enum MatchLevel { None, Possible, CompressedCopy, SameDifferentTags, Exact }

public enum MatchQuality { Same, SourceIsBetter, ExistingIsBetter }

/// <param name="Edited">One is a recolored, retouched or cropped version of the other. Neither is then the better copy, whatever its size.</param>
public sealed record MatchResult(MatchLevel Level, FileRecord Existing, MatchQuality Quality, string Evidence, bool Edited = false);

public static class FileTypes
{
    static readonly HashSet<string> Photo = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jpe", ".png", ".heic", ".heif", ".tif", ".tiff", ".webp", ".gif", ".bmp" };
    static readonly HashSet<string> Raw = new(StringComparer.OrdinalIgnoreCase)
        { ".dng", ".cr2", ".cr3", ".nef", ".arw", ".raf", ".orf", ".rw2" };
    static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".m4v", ".3gp", ".avi", ".mts", ".m2ts", ".mkv", ".wmv", ".mpg", ".mpeg", ".vob", ".iso" };
    public static IReadOnlyCollection<string> VideoTypes => Video;
    static readonly HashSet<string> Sidecar = new(StringComparer.OrdinalIgnoreCase) { ".xmp", ".json" };

    public static MediaKind KindOf(string path)
    {
        var ext = Path.GetExtension(path);
        if (Photo.Contains(ext)) return MediaKind.Photo;
        if (Raw.Contains(ext)) return MediaKind.Raw;
        if (Video.Contains(ext)) return MediaKind.Video;
        if (Sidecar.Contains(ext)) return MediaKind.Sidecar;
        return MediaKind.Other;
    }

    /// <summary>
    /// The extension that fits what is inside a photo. Sharing apps sometimes convert a photo to JPEG but leave the name at .heic.
    /// The name itself is never changed; this only decides how the file is read and written.
    /// </summary>
    public static string TrueExtension(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (!Photo.Contains(ext)) return ext;
        var b = new byte[12];
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (s.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) < b.Length) return ext;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ext; }
        bool At(int i, string text) => System.Text.Encoding.Latin1.GetString(b, i, text.Length) == text;
        var real = b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? ".jpg" : At(1, "PNG\r\n") ? ".png" : At(0, "II*\0") || At(0, "MM\0*") ? ".tif" : At(0, "GIF8") ? ".gif"
            : At(0, "RIFF") && At(8, "WEBP") ? ".webp" : At(4, "ftyp") && new[] { "heic", "heix", "hevc", "heim", "heis", "mif1", "msf1" }.Any(t => At(8, t)) ? ".heic" : ext;
        var same = ext switch { ".jpeg" or ".jpe" => ".jpg", ".tiff" => ".tif", ".heif" => ".heic", _ => ext };
        return same == real ? ext : real;
    }
}

public static class PathRules
{
    public const string HoldingFolderName = "_Deleted by Photo Consolidator";
    public const string PartialMarker = ".fpc-partial";

    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }

    public static bool Same(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is the folder itself or anything below it.</summary>
    public static bool IsUnder(string path, string folder)
    {
        path = Normalize(path);
        folder = Normalize(folder);
        if (string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = folder.EndsWith('\\') ? folder : folder + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInHoldingFolder(string path) =>
        path.Contains("\\" + HoldingFolderName, StringComparison.OrdinalIgnoreCase);

    public static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Normalize(a)), Path.GetPathRoot(Normalize(b)), StringComparison.OrdinalIgnoreCase);

    static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    /// <summary>Turns metadata text into a safe single folder or file name.</summary>
    public static string SafeName(string text)
    {
        var chars = text.Select(c => Invalid.Contains(c) ? '-' : c).ToArray();
        var s = new string(chars).Trim().TrimEnd('.', ' ');
        if (s.Length == 0) s = "_";
        var stem = s.Split('.')[0];
        string[] reserved = ["CON", "PRN", "AUX", "NUL"];
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && char.IsDigit(stem[3])))
            s = "_" + s;
        return s.Length > 120 ? s[..120].TrimEnd('.', ' ') : s;
    }
}
