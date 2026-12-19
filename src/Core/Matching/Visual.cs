using System.Numerics;
using System.Windows.Media.Imaging;

namespace PhotoConsolidator.Core;

/// <summary>Compares how pictures look: a fast fingerprint to find candidates, then a detailed comparison to settle doubt.</summary>
public static class Visual
{
    const int Grid = 64, Freq = 16;
    static readonly double[,] Cos = BuildCos();

    static double[,] BuildCos()
    {
        var c = new double[Freq, Grid];
        for (int u = 0; u < Freq; u++)
            for (int x = 0; x < Grid; x++)
                c[u, x] = Math.Cos(Math.PI * (2 * x + 1) * (u + 1) / (2.0 * Grid)); // skips the constant term
        return c;
    }

    public static VisualPrint? Print(FileRecord f, CancellationToken ct = default)
    {
        if (Dvd.IsPiece(f.Path)) return null; // the first part stands for the whole film
        // Always the same second of a video, so a smaller copy gives nearly the same picture.
        var img = (f.Kind == MediaKind.Video && f.Info?.DurationSeconds is { } length and > 0 ? VideoFrames.At(f.Path, length >= 3 ? 1 : 0.3, 256, 256, ct) : null)
            ?? Imaging.Load(f.Path, 512, f.Info?.Orientation ?? 1);
        return img is null ? null : Print(img);
    }

    /// <summary>256-bit fingerprint from the low frequencies of the picture (the same idea as PDQ).</summary>
    public static VisualPrint Print(BitmapSource img)
    {
        var px = Imaging.Pixels(img, Grid, Grid);
        var gray = new double[Grid, Grid];
        double mr = 0, mg = 0, mb = 0, sat = 0, sum = 0, sq = 0;
        for (int i = 0; i < Grid * Grid; i++)
        {
            double b = px[i * 3], g = px[i * 3 + 1], r = px[i * 3 + 2];
            double y = 0.299 * r + 0.587 * g + 0.114 * b;
            gray[i / Grid, i % Grid] = y;
            mr += r; mg += g; mb += b; sum += y; sq += y * y;
            sat += Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
        }
        const int N = Grid * Grid;
        var tmp = new double[Freq, Grid];
        for (int u = 0; u < Freq; u++)
            for (int x = 0; x < Grid; x++)
            {
                double s = 0;
                for (int y = 0; y < Grid; y++) s += Cos[u, y] * gray[y, x];
                tmp[u, x] = s;
            }
        var dct = new double[Freq * Freq];
        for (int u = 0; u < Freq; u++)
            for (int v = 0; v < Freq; v++)
            {
                double s = 0;
                for (int x = 0; x < Grid; x++) s += Cos[v, x] * tmp[u, x];
                dct[u * Freq + v] = s;
            }
        var sorted = (double[])dct.Clone();
        Array.Sort(sorted);
        double median = (sorted[N / 32 - 1] + sorted[N / 32]) / 2;
        var hash = new byte[32];
        for (int i = 0; i < 256; i++) if (dct[i] > median) hash[i >> 3] |= (byte)(1 << (i & 7));
        double mean = sum / N;
        return new(hash, Math.Sqrt(Math.Max(0, sq / N - mean * mean)), mr / N, mg / N, mb / N, sat / N);
    }

    public static int Distance(byte[] a, byte[] b)
    {
        int d = 0;
        for (int i = 0; i < 32; i += 8) d += BitOperations.PopCount(BitConverter.ToUInt64(a, i) ^ BitConverter.ToUInt64(b, i));
        return d;
    }

    /// <summary>The fingerprint the picture would have after turning it clockwise by 1, 2 or 3 quarters. Worked out from the fingerprint alone.</summary>
    public static byte[] Turned(byte[] hash, int quarters)
    {
        var to = new byte[32];
        for (int u = 0; u < Freq; u++)
            for (int v = 0; v < Freq; v++)
            {
                // Turning swaps the directions, and mirroring one changes the sign of its odd waves.
                int from = quarters == 2 ? u * Freq + v : v * Freq + u;
                bool flip = quarters switch { 1 => v % 2 == 0, 2 => (u + v) % 2 == 1, _ => u % 2 == 0 };
                if ((hash[from >> 3] >> (from & 7) & 1) == 1 != flip) to[(u * Freq + v) >> 3] |= (byte)(1 << (v & 7));
            }
        return to;
    }

    /// <summary>Walls, skies and black frames have too little detail for the fingerprint to mean much.</summary>
    public static bool IsPlain(VisualPrint p) => p.Contrast < 12;

    /// <summary>A black-and-white or recolored version has nearly the same fingerprint but a different overall color.</summary>
    public static bool SameColor(VisualPrint a, VisualPrint b) =>
        Math.Abs(a.Saturation - b.Saturation) < 10 && Math.Abs(a.MeanR - b.MeanR) < 10 &&
        Math.Abs(a.MeanG - b.MeanG) < 10 && Math.Abs(a.MeanB - b.MeanB) < 10;

    public sealed record Similarity(double Overall, double WorstArea);

    /// <summary>Structural comparison. WorstArea exposes a small local change such as a blink or a moved hand.</summary>
    /// <param name="quarters">Turns the first picture clockwise by this many quarters before comparing.</param>
    public static Similarity? Compare(FileRecord a, FileRecord b, int quarters = 0)
    {
        var ia = Imaging.Load(a.Path, 512, a.Info?.Orientation ?? 1);
        var ib = Imaging.Load(b.Path, 512, b.Info?.Orientation ?? 1);
        if (ia is null || ib is null) return null;
        if (quarters != 0)
        {
            ia = new TransformedBitmap(ia, new System.Windows.Media.RotateTransform(quarters * 90));
            ia.Freeze();
        }
        return Compare(ia, ib);
    }

    public static Similarity Compare(BitmapSource a, BitmapSource b)
    {
        double aspect = (double)a.PixelWidth / a.PixelHeight;
        int w = aspect >= 1 ? 256 : Math.Max(32, (int)Math.Round(256 * aspect));
        int h = aspect >= 1 ? Math.Max(32, (int)Math.Round(256 / aspect)) : 256;
        var ga = Gray(Imaging.Pixels(a, w, h));
        var gb = Gray(Imaging.Pixels(b, w, h));
        const int Win = 8, Step = 4;
        const double C1 = 6.5025, C2 = 58.5225;
        int cols = (w - Win) / Step + 1, rows = (h - Win) / Step + 1;
        var map = new double[rows, cols];
        double total = 0;
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
                for (int y = r * Step; y < r * Step + Win; y++)
                    for (int x = c * Step; x < c * Step + Win; x++)
                    {
                        double p = ga[y * w + x], q = gb[y * w + x];
                        sa += p; sb += q; saa += p * p; sbb += q * q; sab += p * q;
                    }
                const double n = Win * Win;
                double ma = sa / n, mb = sb / n, va = saa / n - ma * ma, vb = sbb / n - mb * mb, cov = sab / n - ma * mb;
                double s = (2 * ma * mb + C1) * (2 * cov + C2) / ((ma * ma + mb * mb + C1) * (va + vb + C2));
                map[r, c] = s;
                total += s;
            }
        // Averaging 3 by 3 windows keeps a single noisy spot from deciding the result.
        double worst = 1;
        for (int r = 0; r + 3 <= rows; r++)
            for (int c = 0; c + 3 <= cols; c++)
            {
                double s = 0;
                for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) s += map[r + i, c + j];
                worst = Math.Min(worst, s / 9);
            }
        return new(total / (rows * cols), worst);
    }

    static double[] Gray(byte[] px)
    {
        var g = new double[px.Length / 3];
        for (int i = 0; i < g.Length; i++) g[i] = 0.114 * px[i * 3] + 0.587 * px[i * 3 + 1] + 0.299 * px[i * 3 + 2];
        return g;
    }
}

/// <summary>
/// Finds fingerprints within a given distance without comparing everything with everything.
/// The 256 bits are split into 16 parts. If two differ in at most 31 bits, some part differs in at most one bit.
/// </summary>
public sealed class FingerprintIndex
{
    public const int MaxDistance = 31;
    readonly Dictionary<ushort, List<int>>[] _parts = Enumerable.Range(0, 16).Select(_ => new Dictionary<ushort, List<int>>()).ToArray();
    readonly List<FileRecord> _items = [];

    public void Add(FileRecord r)
    {
        if (r.Visual is null) return;
        int id = _items.Count;
        _items.Add(r);
        for (int p = 0; p < 16; p++)
        {
            var key = BitConverter.ToUInt16(r.Visual.Hash, p * 2);
            if (!_parts[p].TryGetValue(key, out var list)) _parts[p][key] = list = [];
            list.Add(id);
        }
    }

    public List<(FileRecord File, int Distance)> Search(byte[] hash)
    {
        var seen = new HashSet<int>();
        var found = new List<(FileRecord, int)>();
        for (int p = 0; p < 16; p++)
        {
            var key = BitConverter.ToUInt16(hash, p * 2);
            for (int bit = -1; bit < 16; bit++)
            {
                var probe = bit < 0 ? key : (ushort)(key ^ (1 << bit));
                if (!_parts[p].TryGetValue(probe, out var list)) continue;
                foreach (var id in list)
                {
                    if (!seen.Add(id)) continue;
                    int d = Visual.Distance(hash, _items[id].Visual!.Hash);
                    if (d <= MaxDistance) found.Add((_items[id], d));
                }
            }
        }
        found.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        return found;
    }
}
