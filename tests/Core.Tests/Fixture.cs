using System.Windows.Media;
using System.Windows.Media.Imaging;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.Tests;

/// <summary>A throwaway folder with generated photos. Never touches real photos or the real Recycle Bin.</summary>
public class Fixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "fpc-tests", Guid.NewGuid().ToString("N"));
    public Catalog Catalog { get; }
    public Indexer Indexer { get; }
    public FakeTrash Trash { get; }
    public Planner Planner { get; }
    public Executor Executor { get; }

    public Fixture()
    {
        Directory.CreateDirectory(Root);
        Catalog = new Catalog(Path.Combine(Root, "state", "catalog.db"));
        Indexer = new Indexer(Catalog);
        Trash = new FakeTrash(Path.Combine(Root, "trash"));
        Planner = new Planner(Indexer, Trash);
        Executor = new Executor(Catalog, Trash);
    }

    public void Dispose()
    {
        Catalog.Dispose();
        foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(Root, true);
        GC.SuppressFinalize(this);
    }

    public string P(params string[] parts) => Path.GetFullPath(Path.Combine([Root, .. parts]));
    public FolderRules Rules => Catalog.Rules();

    public string Dir(params string[] parts) { var d = P(parts); Directory.CreateDirectory(d); return d; }

    public string Text(string relative, string content)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    public OperationResult Run(OperationPlan plan) => Executor.Run(plan.Confirm());

    /// <summary>Answers "Leave them behind" for every kind of match, as a user bringing in only what is missing would.</summary>
    public static OperationPlan LeaveMatches(OperationPlan plan)
    {
        foreach (var g in plan.Matches.Select(m => m.Key).ToList()) plan.Choices[g] = GroupChoice.LeaveBehind;
        return plan.Recalculate();
    }

    /// <summary>Every file below a folder with its content hash and modified time, to prove nothing changed.</summary>
    public Dictionary<string, string> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f), f => Hashing.Sha256(f) + File.GetLastWriteTimeUtc(f).Ticks);

    public string Photo(string relative, int scene, DateTime? taken = null, string? camera = "TestCam X1", int width = 1600, int height = 1200, int quality = 95, int shot = 0, string? subsec = null, bool gray = false)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        Save(Scene(scene, shot, gray), p, width, height, quality, taken, camera, subsec);
        return p;
    }

    /// <summary>A resized, recompressed copy of an existing file, made from its pixels as an online service would.</summary>
    public string Compress(string source, string relative, int width, int quality, bool keepMetadata)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var r = Scanner.Describe(source)!;
        var info = MetadataReader.Read(r);
        using var s = File.OpenRead(source);
        var frame = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        int h = (int)Math.Round((double)width * frame.PixelHeight / frame.PixelWidth);
        Save(frame, p, width, h, quality, keepMetadata ? info.Taken : null, keepMetadata ? info.CameraModel : null, keepMetadata && info.HasSubSeconds ? info.Taken!.Value.ToString("fff") : null);
        return p;
    }

    static void Save(BitmapSource src, string path, int width, int height, int quality, DateTime? taken, string? camera, string? subsec)
    {
        BitmapSource scaled = src.PixelWidth == width && src.PixelHeight == height ? src
            : FromPixels(Imaging.Pixels(src, width, height), width, height);
        var meta = new BitmapMetadata("jpg");
        if (camera is not null) meta.SetQuery("/app1/ifd/{ushort=272}", camera);
        if (taken is { } t) meta.SetQuery("/app1/ifd/exif/{ushort=36867}", t.ToString("yyyy:MM:dd HH:mm:ss"));
        if (subsec is not null) meta.SetQuery("/app1/ifd/exif/{ushort=37521}", subsec);
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(scaled, null, meta, null));
        using var o = File.Create(path);
        enc.Save(o);
    }

    static BitmapSource FromPixels(byte[] px, int w, int h)
    {
        var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, w * 3);
        b.Freeze();
        return b;
    }

    /// <summary>Photo-like picture: soft light, textured areas and objects. Another shot of a scene moves one object and the hand-held frame a little.</summary>
    static BitmapSource Scene(int seed, int shot, bool gray)
    {
        const int W = 800, H = 600;
        var rnd = new Random(seed * 7919);
        var waves = Enumerable.Range(0, 10).Select(_ => (fx: rnd.NextDouble() * 5, fy: rnd.NextDouble() * 5, ph: rnd.NextDouble() * 6.28, a: 8 + rnd.NextDouble() * 14, c: rnd.Next(3))).ToArray();
        var blobs = Enumerable.Range(0, 14).Select(_ => (x: rnd.NextDouble() * W, y: rnd.NextDouble() * H, r: 25 + rnd.NextDouble() * 90, cr: rnd.Next(256), cg: rnd.Next(256), cb: rnd.Next(256), box: rnd.Next(2) == 0)).ToArray();
        double dx = shot * 3, dy = shot * 2;
        blobs[^1] = blobs[^1] with { x = blobs[^1].x + shot * 45, r = 60 };
        var noise = new Random(seed * 31 + shot);
        var px = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                double u = x + dx, v = y + dy;
                double[] c = [120, 120, 120];
                foreach (var w in waves) c[w.c] += w.a * Math.Sin(w.fx * u / W * 6.28 + w.fy * v / H * 6.28 + w.ph);
                for (int bi = 0; bi < blobs.Length; bi++)
                {
                    var b = blobs[bi];
                    double ex = u - b.x, ey = v - b.y;
                    bool inside = b.box ? Math.Abs(ex) < b.r && Math.Abs(ey) < b.r * 0.7 : ex * ex + ey * ey < b.r * b.r;
                    if (inside) { double tex = 14 * Math.Sin(u / 5.0 + bi) * Math.Cos(v / 6.0); c[2] = b.cr + tex; c[1] = b.cg + tex; c[0] = b.cb + tex; }
                }
                double n = noise.NextDouble() * 8 - 4;
                if (gray) c[0] = c[1] = c[2] = 0.114 * c[0] + 0.587 * c[1] + 0.299 * c[2];
                for (int k = 0; k < 3; k++) px[(y * W + x) * 3 + k] = (byte)Math.Clamp(c[k] + n, 0, 255);
            }
        return FromPixels(px, W, H);
    }
}

/// <summary>Stands in for the Recycle Bin.</summary>
public sealed class FakeTrash(string folder) : ITrash
{
    int _n;
    public string Destination(string path, long size) => "test trash";
    public string Delete(string path)
    {
        Directory.CreateDirectory(folder);
        var to = Path.Combine(folder, $"{++_n}-{Path.GetFileName(path)}");
        File.Move(path, to);
        return to;
    }
    public void Restore(string trashPath, string originalPath) => File.Move(trashPath, originalPath);
    public int Count => Directory.Exists(folder) ? Directory.GetFiles(folder).Length : 0;
}
