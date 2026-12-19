using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PhotoConsolidator.Core;

/// <summary>What differs between two pictures of the same scene, such as a moved hand or closed eyes.</summary>
/// <param name="Overlay">Transparent picture in the shape of the first one, with the changed areas marked.</param>
/// <param name="SecondToFirst">Lines the second picture up with the first. Works on positions from 0 to 1.</param>
/// <param name="Areas">Number of separate changed areas.</param>
/// <param name="Share">Changed part of the picture, from 0 to 1.</param>
/// <param name="Shifted">The camera had moved between the two, by more than a trace.</param>
/// <param name="Recolored">The colors differ overall, as after a restoration. Areas are then marked for their color too.</param>
/// <param name="SameScene">False for two different pictures. Nothing is marked then, since it would be everything.</param>
public sealed record PictureDifference(BitmapSource Overlay, Matrix SecondToFirst, int Areas, double Share, bool Shifted, bool OtherShape, bool SameScene, bool Recolored = false);

/// <summary>
/// Finds real changes and ignores what is not one: a slightly moved camera, a different exposure, resizing and compression.
/// </summary>
public static class Difference
{
    const int Side = 1000;

    /// <param name="sensitivity">From 0 (only large changes) to 1 (also faint ones).</param>
    public static PictureDifference Find(BitmapSource a, BitmapSource b, double sensitivity = 0.5, CancellationToken ct = default)
    {
        // Compared at the size of the smaller one, since enlarging adds nothing that could be compared.
        double side = Math.Min(Side, Math.Min(Math.Max(a.PixelWidth, a.PixelHeight), Math.Max(b.PixelWidth, b.PixelHeight)));
        double scale = side / Math.Max(a.PixelWidth, a.PixelHeight);
        int w = Math.Max(16, (int)Math.Round(a.PixelWidth * scale)), h = Math.Max(16, (int)Math.Round(a.PixelHeight * scale));
        bool otherShape = Math.Abs((double)a.PixelWidth / a.PixelHeight / ((double)b.PixelWidth / b.PixelHeight) - 1) > 0.02;
        var (pa, pb) = (Imaging.Pixels(a, w, h), Imaging.Pixels(b, w, h));
        ct.ThrowIfCancellationRequested();
        var (ga, gb) = (new Plane(w, h, pa), new Plane(w, h, pb));

        var (t, found) = LineUp(ga, gb, ct);
        var (warped, inside) = Warp(pb, w, h, t.At);
        // Repeating patterns such as blinds or fences can seem to line up by chance, so the whole has to look alike too.
        // On real photos, useful pairs of one scene scored 0.59 or more and unrelated pictures 0.45 or less.
        if (Alike(ga, warped, inside) < (found ? 0.55 : 0.75)) return new(Draw(new byte[w * h], w, h), Matrix.Identity, 0, 1, false, otherShape, false);
        var drift = Drift(ga, new Plane(w, h, warped), inside, ct);
        if (drift is not null) (warped, inside) = Warp(pb, w, h, (x, y) => { var (dx, dy) = drift(x, y); return t.At(x + dx, y + dy); });
        MatchExposure(pa, warped, inside);
        ct.ThrowIfCancellationRequested();
        var (mask, areas, share) = Changes(pa, warped, inside, w, h, sensitivity, ct);

        // From pixel positions, first to second, to positions from 0 to 1, second to first.
        var m = new Matrix(t.XX, t.YX * w / h, t.XY * h / w, t.YY, t.X0 / w, t.Y0 / h);
        m.Invert();
        bool shifted = Math.Abs(t.X0 + t.XX * w / 2 + t.XY * h / 2 - w / 2.0) + Math.Abs(t.Y0 + t.YX * w / 2 + t.YY * h / 2 - h / 2.0) > 1.5;
        return new(Draw(mask, w, h), m, areas, share, shifted, otherShape, true, !Visual.SameColor(Visual.Print(a), Visual.Print(b)));
    }

    /// <summary>How well two pictures agree after lining them up, whatever their brightness and color. Null when they cannot be lined up.</summary>
    /// <param name="Overall">Likeness of the whole, up to 1.</param>
    /// <param name="Detail">Average likeness of small areas that show something.</param>
    /// <param name="Weakest">Likeness of the weakest tenth of those areas. A person who moved shows here.</param>
    /// <param name="Cropped">One shows a little more around the edges than the other.</param>
    public sealed record Agreement(double Overall, double Detail, double Weakest, bool Cropped);

    /// <summary>Recognizes an edited version: recolored, brightened, retouched or slightly cropped.</summary>
    public static Agreement? Agree(BitmapSource a, BitmapSource b, CancellationToken ct = default)
    {
        double scale = 512.0 / Math.Max(a.PixelWidth, a.PixelHeight);
        int w = Math.Max(16, (int)Math.Round(a.PixelWidth * scale)), h = Math.Max(16, (int)Math.Round(a.PixelHeight * scale));
        var (pa, pb) = (Imaging.Pixels(a, w, h), Imaging.Pixels(b, w, h));
        var (ga, gb) = (new Plane(w, h, pa), new Plane(w, h, pb));
        var (t, found) = LineUp(ga, gb, ct);
        if (!found) return null;
        var (warped, inside) = Warp(pb, w, h, t.At);
        var gw = new Plane(w, h, warped);
        const int Block = 32;
        var areas = new List<double>();
        for (int y = 0; y + Block <= h; y += Block / 2)
            for (int x = 0; x + Block <= w; x += Block / 2)
            {
                if (!inside[y * w + x] || !inside[y * w + x + Block - 1] || !inside[(y + Block - 1) * w + x] || !inside[(y + Block - 1) * w + x + Block - 1]) continue;
                if (HasCorners(ga, x, y, Block) && HasCorners(gw, x, y, Block)) areas.Add(Likeness(ga, gw, x, y, Block, Block, 0, 0));
            }
        if (areas.Count < 12) return null;
        areas.Sort();
        bool cropped = new[] { (0, 0), (w, 0), (0, h), (w, h) }.Any(c => { var (u, v) = t.At(c.Item1, c.Item2); return Math.Abs(u - c.Item1) > w * 0.01 || Math.Abs(v - c.Item2) > h * 0.01; });
        return new(Alike(ga, warped, inside), areas.Average(), areas.Take(Math.Max(1, areas.Count / 10)).Average(), cropped);
    }

    /// <summary>Position (x, y) in the first picture is (XX x + XY y + X0, YX x + YY y + Y0) in the second.</summary>
    readonly record struct Affine(double XX, double XY, double X0, double YX, double YY, double Y0)
    {
        public static readonly Affine None = new(1, 0, 0, 0, 1, 0);
        public (double X, double Y) At(double x, double y) => (XX * x + XY * y + X0, YX * x + YY * y + Y0);
        public Affine Scaled(double s) => this with { X0 = X0 * s, Y0 = Y0 * s };
        /// <summary>Two shots of one scene never need more than a small turn, zoom or shear.</summary>
        public bool IsSmall => Math.Abs(XX - 1) < 0.12 && Math.Abs(YY - 1) < 0.12 && Math.Abs(XY) < 0.12 && Math.Abs(YX) < 0.12;
    }

    sealed class Plane
    {
        public readonly int W, H;
        public readonly float[] V;
        Plane(int w, int h) => (W, H, V) = (w, h, new float[w * h]);
        public Plane(int w, int h, byte[] bgr) : this(w, h) { for (int i = 0; i < V.Length; i++) V[i] = 0.114f * bgr[i * 3] + 0.587f * bgr[i * 3 + 1] + 0.299f * bgr[i * 3 + 2]; }

        public Plane(int w, int h, float[] bgr) : this(w, h) { for (int i = 0; i < V.Length; i++) V[i] = 0.114f * bgr[i * 3] + 0.587f * bgr[i * 3 + 1] + 0.299f * bgr[i * 3 + 2]; }

        public Plane Smaller(int f)
        {
            if (f <= 1) return this;
            var p = new Plane(Math.Max(1, W / f), Math.Max(1, H / f));
            for (int y = 0; y < p.H; y++)
                for (int x = 0; x < p.W; x++)
                {
                    float s = 0;
                    for (int j = 0; j < f; j++) for (int i = 0; i < f; i++) s += V[(y * f + j) * W + x * f + i];
                    p.V[y * p.W + x] = s / (f * f);
                }
            return p;
        }
    }

    // ---- lining up ----

    /// <returns>How the second picture lies over the first, and whether enough of both was recognized to be sure.</returns>
    static (Affine, bool) LineUp(Plane a, Plane b, CancellationToken ct)
    {
        // Roughly first, on a very small version, then finer and finer by following many small patches.
        int f = Math.Max(1, (int)Math.Round(Math.Max(a.W, a.H) / 100.0));
        var (sa, sb) = (a.Smaller(f), b.Smaller(f));
        int reach = Math.Max(2, Math.Max(sa.W, sa.H) / 10);
        (double Score, int X, int Y) best = (double.MinValue, 0, 0);
        for (int dy = -reach; dy <= reach; dy++)
            for (int dx = -reach; dx <= reach; dx++)
                if (Likeness(sa, sb, Math.Max(0, -dx), Math.Max(0, -dy), sa.W - Math.Abs(dx), sa.H - Math.Abs(dy), dx, dy) is var s && s - 0.0004 * (Math.Abs(dx) + Math.Abs(dy)) > best.Score)
                    best = (s - 0.0004 * (Math.Abs(dx) + Math.Abs(dy)), dx, dy);
        var t = Affine.None with { X0 = best.X * f, Y0 = best.Y * f };
        bool found = false;
        foreach (var (factor, patch, search) in new[] { (Math.Max(1, f / 3), 20, 6), (1, 28, 4) })
        {
            ct.ThrowIfCancellationRequested();
            var better = Follow(a.Smaller(factor), b.Smaller(factor), t.Scaled(1.0 / factor), patch, search);
            // When the camera moved further, only the coarse round succeeds. That is enough; the rest is left to Drift.
            if (better is { } n) (t, found) = (n.Scaled(factor), true);
        }
        // If all this did not help, the pictures are better compared as they are.
        return (found && Average(a, b, t) < Average(a, b, Affine.None) * 0.98 ? t : Affine.None, found);
    }

    /// <summary>Correlation of two areas, from -1 to 1. Does not care about brightness or contrast.</summary>
    static double Likeness(Plane a, Plane b, int x0, int y0, int w, int h, int dx, int dy)
    {
        double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        for (int y = y0; y < y0 + h; y++)
        {
            int i = y * a.W + x0, j = (y + dy) * b.W + x0 + dx;
            for (int x = 0; x < w; x++) { double p = a.V[i + x], q = b.V[j + x]; sa += p; sb += q; saa += p * p; sbb += q * q; sab += p * q; }
        }
        double n = w * h, va = saa - sa * sa / n, vb = sbb - sb * sb / n;
        return va < 1 || vb < 1 ? 0 : (sab - sa * sb / n) / Math.Sqrt(va * vb);
    }

    static Affine? Follow(Plane a, Plane b, Affine start, int patch, int search)
    {
        var found = new List<(double X, double Y, double U, double V)>();
        int step = Math.Max(patch, (int)Math.Sqrt((double)a.W * a.H / 500));
        for (int y = 0; y + patch <= a.H; y += step)
            for (int x = 0; x + patch <= a.W; x += step)
            {
                if (!HasCorners(a, x, y, patch)) continue;
                var (cx, cy) = (x + patch / 2.0, y + patch / 2.0);
                var (ux, uy) = start.At(cx, cy);
                int ox = (int)Math.Round(ux - cx), oy = (int)Math.Round(uy - cy);
                var scores = new double[2 * search + 3, 2 * search + 3];
                (double S, int X, int Y) best = (-1, 0, 0);
                for (int dy = -search - 1; dy <= search + 1; dy++)
                    for (int dx = -search - 1; dx <= search + 1; dx++)
                    {
                        int bx = x + ox + dx, by = y + oy + dy;
                        double s = bx < 0 || by < 0 || bx + patch > b.W || by + patch > b.H ? -1 : Likeness(a, b, x, y, patch, patch, ox + dx, oy + dy);
                        scores[dy + search + 1, dx + search + 1] = s;
                        if (s > best.S) best = (s, dx, dy);
                    }
                if (best.S < 0.8 || Math.Abs(best.X) > search || Math.Abs(best.Y) > search) continue;
                double At(int dx, int dy) => scores[best.Y + dy + search + 1, best.X + dx + search + 1];
                // The best position lies between pixels; a curve through the neighbors finds it.
                static double Between(double l, double c, double r) { double d = l - 2 * c + r; return l < 0 || r < 0 || d >= 0 ? 0 : Math.Clamp((l - r) / (2 * d), -0.5, 0.5); }
                found.Add((cx, cy, cx + ox + best.X + Between(At(-1, 0), best.S, At(1, 0)), cy + oy + best.Y + Between(At(0, -1), best.S, At(0, 1))));
            }
        if (found.Count < 8) return null;

        // Patches on things that moved by themselves disagree with the rest. Find the movement most patches share.
        var rnd = new Random(1);
        List<(double X, double Y, double U, double V)> agree = [];
        for (int round = 0; round < 300; round++)
        {
            var pick = new[] { found[rnd.Next(found.Count)], found[rnd.Next(found.Count)], found[rnd.Next(found.Count)] };
            if (Fit(pick) is not { IsSmall: true } guess) continue;
            var with = found.Where(p => Off(guess, p) < 1.2).ToList();
            if (with.Count > agree.Count) agree = with;
        }
        if (agree.Count < Math.Max(6, found.Count * 0.3)) return null;
        return Fit(agree) is { IsSmall: true } t ? t : null;

        static double Off(Affine t, (double X, double Y, double U, double V) p) { var (u, v) = t.At(p.X, p.Y); return Math.Max(Math.Abs(u - p.U), Math.Abs(v - p.V)); }
    }

    /// <summary>A patch can only be followed if it has detail in both directions.</summary>
    static bool HasCorners(Plane a, int x0, int y0, int n)
    {
        double xx = 0, yy = 0, xy = 0;
        for (int y = y0; y < y0 + n - 1; y++)
            for (int x = x0; x < x0 + n - 1; x++)
            {
                double gx = a.V[y * a.W + x + 1] - a.V[y * a.W + x], gy = a.V[(y + 1) * a.W + x] - a.V[y * a.W + x];
                xx += gx * gx; yy += gy * gy; xy += gx * gy;
            }
        return (xx + yy - Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy)) / (2.0 * n * n) > 3;
    }

    /// <summary>Least squares. Null when the points lie on a line.</summary>
    static Affine? Fit(IReadOnlyCollection<(double X, double Y, double U, double V)> p)
    {
        double mx = p.Average(q => q.X), my = p.Average(q => q.Y), mu = p.Average(q => q.U), mv = p.Average(q => q.V);
        double xx = 0, xy = 0, yy = 0, xu = 0, yu = 0, xv = 0, yv = 0;
        foreach (var q in p)
        {
            double x = q.X - mx, y = q.Y - my, u = q.U - mu, v = q.V - mv;
            xx += x * x; xy += x * y; yy += y * y; xu += x * u; yu += y * u; xv += x * v; yv += y * v;
        }
        double d = xx * yy - xy * xy;
        if (d < 1e-3 * (xx + yy) * (xx + yy) || d == 0) return null;
        double a = (xu * yy - yu * xy) / d, b = (yu * xx - xu * xy) / d, c = (xv * yy - yv * xy) / d, e = (yv * xx - xv * xy) / d;
        return new(a, b, mu - a * mx - b * my, c, e, mv - c * mx - e * my);
    }

    static double Average(Plane a, Plane b, Affine t)
    {
        double sum = 0;
        int n = 0;
        for (int y = 0; y < a.H; y += 3)
            for (int x = 0; x < a.W; x += 3)
            {
                var (u, v) = t.At(x, y);
                int i = (int)Math.Round(u), j = (int)Math.Round(v);
                if (i < 0 || j < 0 || i >= b.W || j >= b.H) continue;
                sum += Math.Abs(a.V[y * a.W + x] - b.V[j * b.W + i]);
                n++;
            }
        return n < a.W * a.H / 9 / 3 ? double.MaxValue : sum / n;
    }

    static (float[] Pixels, bool[] Inside) Warp(byte[] src, int w, int h, Func<double, double, (double X, double Y)> from)
    {
        var (result, inside) = (new float[w * h * 3], new bool[w * h]);
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var (u, v) = from(x, y);
                if (u < 0 || v < 0 || u > w - 1 || v > h - 1) continue;
                int i = Math.Min((int)u, w - 2), j = Math.Min((int)v, h - 2);
                double fu = u - i, fv = v - j;
                int k = (j * w + i) * 3, o = (y * w + x) * 3;
                for (int c = 0; c < 3; c++)
                    result[o + c] = (float)((src[k + c] * (1 - fu) + src[k + 3 + c] * fu) * (1 - fv) + (src[k + w * 3 + c] * (1 - fu) + src[k + w * 3 + 3 + c] * fu) * fv);
                inside[y * w + x] = true;
            }
        });
        return (result, inside);
    }

    /// <summary>Overall likeness, whatever the brightness.</summary>
    static double Alike(Plane a, float[] bgr, bool[] inside)
    {
        double n = 0, sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        for (int i = 0; i < inside.Length; i += 5)
        {
            if (!inside[i]) continue;
            double p = a.V[i], q = 0.114 * bgr[i * 3] + 0.587 * bgr[i * 3 + 1] + 0.299 * bgr[i * 3 + 2];
            n++; sa += p; sb += q; saa += p * p; sbb += q * q; sab += p * q;
        }
        double va = saa - sa * sa / n, vb = sbb - sb * sb / n;
        return n < 50 ? 0 : va < n && vb < n ? 1 : va < n || vb < n ? 0 : (sab - sa * sb / n) / Math.Sqrt(va * vb);
    }

    /// <summary>
    /// When the camera moves, near things shift more than far ones. Follows that gradual shift across the picture.
    /// Each spot takes the typical shift of a wide area around it, so something small that moved by itself does not count and stays marked.
    /// </summary>
    static Func<double, double, (double X, double Y)>? Drift(Plane a, Plane b, bool[] inside, CancellationToken ct)
    {
        const int Step = 32, Patch = 24, Search = 8; // patch and search at half size
        if (a.W < 200 || a.H < 200) return null;
        var (ha, hb) = (a.Smaller(2), b.Smaller(2));
        int cols = (a.W - 2 * Patch) / Step + 1, rows = (a.H - 2 * Patch) / Step + 1;
        var found = new (double X, double Y)?[rows, cols];
        Parallel.For(0, rows, new ParallelOptions { CancellationToken = ct }, r =>
        {
            for (int c = 0; c < cols; c++)
            {
                int x = c * Step / 2, y = r * Step / 2;
                if (!inside[y * 2 * a.W + x * 2] || !inside[(y + Patch - 1) * 2 * a.W + (x + Patch - 1) * 2] || !HasCorners(ha, x, y, Patch)) continue;
                (double S, int X, int Y) best = (-1, 0, 0);
                for (int dy = -Search; dy <= Search; dy++)
                    for (int dx = -Search; dx <= Search; dx++)
                        if (x + dx >= 0 && y + dy >= 0 && x + dx + Patch <= ha.W && y + dy + Patch <= ha.H && Likeness(ha, hb, x, y, Patch, Patch, dx, dy) is var s && s > best.S) best = (s, dx, dy);
                if (best.S < 0.8 || Math.Abs(best.X) == Search || Math.Abs(best.Y) == Search) continue;
                (double S, int X, int Y) fine = (-1, 0, 0);
                for (int dy = best.Y * 2 - 1; dy <= best.Y * 2 + 1; dy++)
                    for (int dx = best.X * 2 - 1; dx <= best.X * 2 + 1; dx++)
                        if (2 * x + dx >= 0 && 2 * y + dy >= 0 && 2 * (x + Patch) + dx <= a.W && 2 * (y + Patch) + dy <= a.H && Likeness(a, b, 2 * x, 2 * y, 2 * Patch, 2 * Patch, dx, dy) is var s && s > fine.S) fine = (s, dx, dy);
                if (fine.S >= 0.8) found[r, c] = (fine.X, fine.Y);
            }
        });
        var typical = new (double X, double Y)[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                for (int reach = 3; reach <= 9; reach += 3)
                {
                    var (xs, ys) = (new List<double>(), new List<double>());
                    for (int j = Math.Max(0, r - reach); j <= Math.Min(rows - 1, r + reach); j++)
                        for (int i = Math.Max(0, c - reach); i <= Math.Min(cols - 1, c + reach); i++)
                            if (found[j, i] is { } f) { xs.Add(f.X); ys.Add(f.Y); }
                    if (xs.Count < 8) continue;
                    xs.Sort(); ys.Sort();
                    typical[r, c] = (xs[xs.Count / 2], ys[ys.Count / 2]);
                    break;
                }
        return (x, y) =>
        {
            double gx = Math.Clamp((x - Patch) / Step, 0, cols - 1), gy = Math.Clamp((y - Patch) / Step, 0, rows - 1);
            int c = Math.Min((int)gx, Math.Max(0, cols - 2)), r = Math.Min((int)gy, Math.Max(0, rows - 2)), c2 = Math.Min(c + 1, cols - 1), r2 = Math.Min(r + 1, rows - 1);
            double fx = gx - c, fy = gy - r;
            double Mix(double p, double q, double s, double u) => (p * (1 - fx) + q * fx) * (1 - fy) + (s * (1 - fx) + u * fx) * fy;
            return (Mix(typical[r, c].X, typical[r, c2].X, typical[r2, c].X, typical[r2, c2].X), Mix(typical[r, c].Y, typical[r, c2].Y, typical[r2, c].Y, typical[r2, c2].Y));
        };
    }

    /// <summary>Evens out overall brightness and color. The second round leaves out what still differs, since that is a real change.</summary>
    static void MatchExposure(byte[] a, float[] b, bool[] inside)
    {
        for (int c = 0; c < 3; c++)
        {
            double gain = 1, offset = 0, limit = double.MaxValue;
            for (int round = 0; round < 3; round++)
            {
                double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, off = 0;
                for (int i = 0; i < inside.Length; i += 2)
                {
                    if (!inside[i]) continue;
                    double x = b[i * 3 + c], y = a[i * 3 + c], e = Math.Abs(gain * x + offset - y);
                    if (e > limit) continue;
                    n++; sx += x; sy += y; sxx += x * x; sxy += x * y; off += e;
                }
                double d = n * sxx - sx * sx;
                if (n < 100 || d <= 0) break;
                gain = Math.Clamp((n * sxy - sx * sy) / d, 0.5, 2);
                offset = (sy - gain * sx) / n;
                limit = Math.Max(12, 2 * off / n);
            }
            for (int i = c; i < b.Length; i += 3) b[i] = (float)(gain * b[i] + offset);
        }
    }

    // ---- changes ----

    static (byte[] Mask, int Areas, double Share) Changes(byte[] a, float[] b, bool[] inside, int w, int h, double sensitivity, CancellationToken ct)
    {
        var d = new float[w * h];
        Parallel.For(1, h - 1, new ParallelOptions { CancellationToken = ct }, y =>
        {
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if (!inside[i] || !inside[i - w - 1] || !inside[i - w + 1] || !inside[i + w - 1] || !inside[i + w + 1]) continue;
                // A pixel that has its like right next to it in the other picture did not change; edges are never lined up perfectly.
                float fromA = float.MaxValue, fromB = float.MaxValue, low = 255, high = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int j = i + dy * w + dx;
                        float g = a[j * 3 + 1];
                        if (g < low) low = g;
                        if (g > high) high = g;
                        if (!inside[j]) continue;
                        fromA = Math.Min(fromA, Apart(a[i * 3] - b[j * 3], a[i * 3 + 1] - b[j * 3 + 1], a[i * 3 + 2] - b[j * 3 + 2]));
                        fromB = Math.Min(fromB, Apart(a[j * 3] - b[i * 3], a[j * 3 + 1] - b[i * 3 + 1], a[j * 3 + 2] - b[i * 3 + 2]));
                    }
                // Compression does the most harm around sharp edges, so those need a larger difference to count.
                d[i] = Math.Max(fromA, fromB) / (1 + (high - low) / 80);
            }
        });
        d = Blur(Blur(d, w, h), w, h);

        var sample = new List<float>();
        for (int i = 0; i < d.Length; i += 7) if (inside[i]) sample.Add(d[i]);
        if (sample.Count == 0) return (new byte[w * h], 0, 0);
        sample.Sort();
        // What differs a little everywhere is noise or compression. A real change has to stand out from it.
        double limit = Math.Max(3 + 15 * (1 - Math.Clamp(sensitivity, 0, 1)), Math.Min(25, 3.5 * sample[sample.Count / 2]));
        var mask = new byte[w * h];
        for (int i = 0; i < d.Length; i++) if (d[i] > limit) mask[i] = 1;
        int least = Math.Max(8, (int)(w * h * 0.00004));
        Areas(mask, w, h, least, d, limit * 1.4);
        mask = Grow(mask, w, h, Math.Max(3, w / 200));
        int areas = Areas(mask, w, h, 0, null, 0);
        return (mask, areas, mask.Count(m => m != 0) / (double)Math.Max(1, inside.Count(i => i)));
    }

    /// <summary>Mostly brightness. Compression stores color coarsely, so on its own a color difference means less.</summary>
    static float Apart(float blue, float green, float red)
    {
        float y = 0.114f * blue + 0.587f * green + 0.299f * red;
        return Math.Abs(y) + 0.2f * (Math.Abs(blue - y) + Math.Abs(red - y));
    }

    static float[] Blur(float[] s, int w, int h)
    {
        var r = new float[s.Length];
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                r[i] = (s[i - w - 1] + s[i - w] + s[i - w + 1] + s[i - 1] + s[i] + s[i + 1] + s[i + w - 1] + s[i + w] + s[i + w + 1]) / 9;
            }
        return r;
    }

    static byte[] Grow(byte[] m, int w, int h, int by)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            var r = new byte[m.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    if (m[y * w + x] == 0) continue;
                    if (pass == 0) for (int i = Math.Max(0, x - by); i <= Math.Min(w - 1, x + by); i++) r[y * w + i] = 1;
                    else for (int j = Math.Max(0, y - by); j <= Math.Min(h - 1, y + by); j++) r[j * w + x] = 1;
                }
            m = r;
        }
        return m;
    }

    /// <summary>Counts connected areas, and wipes those that are too small or too faint to be a real change.</summary>
    static int Areas(byte[] m, int w, int h, int least, float[]? strength, double peak)
    {
        var seen = new bool[m.Length];
        var stack = new Stack<int>();
        var area = new List<int>();
        int count = 0;
        for (int s = 0; s < m.Length; s++)
        {
            if (m[s] == 0 || seen[s]) continue;
            area.Clear();
            stack.Push(s);
            seen[s] = true;
            float top = 0;
            while (stack.Count > 0)
            {
                int i = stack.Pop(), x = i % w;
                area.Add(i);
                if (strength is not null) top = Math.Max(top, strength[i]);
                void Go(int j) { if (m[j] != 0 && !seen[j]) { seen[j] = true; stack.Push(j); } }
                if (x > 0) Go(i - 1);
                if (x < w - 1) Go(i + 1);
                if (i >= w) Go(i - w);
                if (i + w < m.Length) Go(i + w);
            }
            if (area.Count < least || strength is not null && top < peak) foreach (var i in area) m[i] = 0; else count++;
        }
        return count;
    }

    /// <summary>A light tint with a clear outline, so that what changed stays visible underneath.</summary>
    static BitmapSource Draw(byte[] mask, int w, int h)
    {
        var px = new byte[w * h * 4];
        int edge = Math.Max(1, w / 400);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (mask[y * w + x] == 0) continue;
                bool rim = x < edge || y < edge || x >= w - edge || y >= h - edge || mask[y * w + x - edge] == 0 || mask[y * w + x + edge] == 0 || mask[(y - edge) * w + x] == 0 || mask[(y + edge) * w + x] == 0;
                int o = (y * w + x) * 4;
                (px[o], px[o + 1], px[o + 2], px[o + 3]) = (200, 0, 255, rim ? (byte)255 : (byte)70);
            }
        var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        b.Freeze();
        return b;
    }
}
