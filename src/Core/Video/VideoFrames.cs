using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PhotoConsolidator.Core;

/// <summary>Single pictures out of a video, used to compare videos and to show them side by side.</summary>
public static class VideoFrames
{
    /// <summary>Where in a video to look, as a share of its length. The very start and end are often black.</summary>
    public static readonly double[] Moments = [0.08, 0.22, 0.36, 0.5, 0.64, 0.78, 0.92];

    /// <summary>The picture at a moment, stretched to an exact size. Null when the video cannot be decoded.</summary>
    public static BitmapSource? At(string path, double seconds, int width, int height, CancellationToken ct = default)
    {
        if (!Tools.HasFfmpeg || Dvd.Input(path) is not { } input) return null;
        // In MPEG a jump lands on the next complete picture, up to half a second late. Jumping a little short and decoding from there is exact.
        double before = Path.GetExtension(path).ToLowerInvariant() is ".mpg" or ".mpeg" or ".vob" or ".iso" or ".mts" or ".m2ts" ? Math.Min(3, seconds) : 0;
        static string Text(double s) => s.ToString("F3", CultureInfo.InvariantCulture);
        var (code, data) = Tools.RunBinary("ffmpeg", ["-v", "error", "-nostdin", "-ss", Text(seconds - before), "-i", input, .. before > 0 ? ["-ss", Text(before)] : Array.Empty<string>(),
            "-map", "0:v:0", "-frames:v", "1", "-vf", $"scale={width}:{height}:flags=area", "-pix_fmt", "bgr24", "-f", "rawvideo", "-"], ct);
        if (code != 0 || data.Length != width * height * 3) return null;
        var b = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, data, width * 3);
        b.Freeze();
        return b;
    }

    /// <summary>In its own proportions, for showing.</summary>
    public static BitmapSource? Show(FileRecord f, double moment, int maxSide, CancellationToken ct = default)
    {
        if (f.Info is not { Width: > 0, Height: > 0, DurationSeconds: { } length } i) return Imaging.ShellThumbnail(f.Path, maxSide);
        return Show(f.Path, i.Width, i.Height, i.DotShape, length * moment, maxSide, ct) ?? Imaging.ShellThumbnail(f.Path, maxSide);
    }

    internal static BitmapSource? Show(string path, int width, int height, double dotShape, double seconds, int maxSide, CancellationToken ct = default)
    {
        double wide = width * dotShape, scale = Math.Min(1, maxSide / Math.Max(wide, height));
        return At(path, seconds, Math.Max(2, (int)(wide * scale)), Math.Max(2, (int)(height * scale)), ct);
    }

    /// <summary>One fingerprint per moment; empty where a picture is missing or too plain to say anything.</summary>
    /// <param name="length">Seconds to count from. A copy is often a fraction of a second longer, so both videos must use the same length to show the same instant.</param>
    public static byte[][] Prints(FileRecord f, double length, CancellationToken ct = default) =>
        Moments.Select(m => At(f.Path, length * m, 256, 256, ct) is { } b && Visual.Print(b) is var p && !Visual.IsPlain(p) ? p.Hash : []).ToArray();
}
