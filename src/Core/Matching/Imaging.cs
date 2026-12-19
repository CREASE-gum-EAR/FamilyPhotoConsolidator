using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PhotoConsolidator.Core;

/// <summary>Decodes pictures with the codecs in Windows, and falls back to the thumbnails Explorer uses (also for video).</summary>
public static class Imaging
{
    public static (int, int) TryGetSize(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var d = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            return (d.Frames[0].PixelWidth, d.Frames[0].PixelHeight);
        }
        catch (Exception e) when (IsDecodeError(e)) { return (0, 0); }
    }

    static bool IsDecodeError(Exception e) =>
        e is NotSupportedException or IOException or UnauthorizedAccessException or COMException or ArgumentException or InvalidOperationException or OverflowException or FormatException;

    /// <summary>Decodes to fit within maxSide, upright. Frozen, so it can be used from any thread. Null when not decodable.</summary>
    public static BitmapSource? Load(string path, int maxSide, int orientation = 1)
    {
        if (Dvd.IsImage(path)) return Containers.Measure(path) is { Width: > 0, Height: > 0, Seconds: > 0 } dvd ? VideoFrames.Show(path, dvd.Width, dvd.Height, dvd.DotShape, dvd.Seconds.Value * 0.08, maxSide) : null;
        if (FileTypes.KindOf(path) is MediaKind.Video) return ShellThumbnail(path, maxSide);
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var probe = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            int w = probe.Frames[0].PixelWidth, h = probe.Frames[0].PixelHeight;
            s.Position = 0;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.StreamSource = s;
            if (Math.Max(w, h) > maxSide)
            {
                if (w >= h) bi.DecodePixelWidth = maxSide; else bi.DecodePixelHeight = maxSide;
            }
            bi.EndInit();
            bi.Freeze();
            return Orient(bi, orientation);
        }
        catch (Exception e) when (IsDecodeError(e)) { return ShellThumbnail(path, maxSide); }
    }

    public static BitmapSource Orient(BitmapSource src, int orientation)
    {
        Transform? t = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new MatrixTransform(0, 1, 1, 0, 0, 0),
            6 => new RotateTransform(90),
            7 => new MatrixTransform(0, -1, -1, 0, 0, 0),
            8 => new RotateTransform(270),
            _ => null
        };
        if (t is null) return src;
        var tb = new TransformedBitmap(src, t);
        var copy = new WriteableBitmap(tb);
        copy.Freeze();
        return copy;
    }

    /// <summary>Pixels scaled to an exact size as BGR, 3 bytes each.</summary>
    public static byte[] Pixels(BitmapSource src, int w, int h)
    {
        // Shrink by averaging. WIC's own scaling skips pixels, which would make fingerprints unstable.
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgr24, null, 0);
        int sw = conv.PixelWidth, sh = conv.PixelHeight, stride = sw * 3;
        var data = new byte[stride * sh];
        conv.CopyPixels(data, stride, 0);
        var result = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            double y0 = y * (double)sh / h, y1 = (y + 1) * (double)sh / h;
            for (int x = 0; x < w; x++)
            {
                double x0 = x * (double)sw / w, x1 = (x + 1) * (double)sw / w;
                double b = 0, g = 0, r = 0, area = 0;
                for (int yy = (int)y0; yy < Math.Min(sh, (int)Math.Ceiling(y1)); yy++)
                {
                    double wy = Math.Min(y1, yy + 1) - Math.Max(y0, yy);
                    if (wy <= 0) continue;
                    for (int xx = (int)x0; xx < Math.Min(sw, (int)Math.Ceiling(x1)); xx++)
                    {
                        double wt = (Math.Min(x1, xx + 1) - Math.Max(x0, xx)) * wy;
                        if (wt <= 0) continue;
                        int i = yy * stride + xx * 3;
                        b += data[i] * wt; g += data[i + 1] * wt; r += data[i + 2] * wt; area += wt;
                    }
                }
                int o = (y * w + x) * 3;
                result[o] = (byte)Math.Round(b / area); result[o + 1] = (byte)Math.Round(g / area); result[o + 2] = (byte)Math.Round(r / area);
            }
        }
        return result;
    }

    public static BitmapSource? ShellThumbnail(string path, int size)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) != 0 || factory is null) return null;
            const int ThumbnailOnly = 0x8, BiggerOk = 0x1;
            if (factory.GetImage(new SIZE { cx = Math.Min(size, 1024), cy = Math.Min(size, 1024) }, ThumbnailOnly | BiggerOk, out hbmp) != 0) return null;
            var src = Imaging_CreateFromHBitmap(hbmp);
            src.Freeze();
            return src;
        }
        catch (Exception e) when (IsDecodeError(e)) { return null; }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    static BitmapSource Imaging_CreateFromHBitmap(IntPtr h) =>
        System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(h, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, out IShellItemImageFactory? item);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr h);
}
