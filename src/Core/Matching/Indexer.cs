using System.Numerics;

namespace PhotoConsolidator.Core;

public sealed record Progress(string Text, int Done, int Total);
/// <summary>Reads files as needed and remembers the results in the catalog.</summary>
public sealed class Indexer(Catalog catalog)
{
    public Catalog Catalog => catalog;
    public Strictness Strictness { get; set; } = Strictness.Normal;

    /// <summary>Two parallel reads at most: more makes spinning disks and network drives slower, not faster.</summary>
    static ParallelOptions Par(CancellationToken ct, int n = 2) => new() { MaxDegreeOfParallelism = n, CancellationToken = ct };

    /// <summary>Opening pictures is mostly work for the processor, so a few more at a time.</summary>
    internal static ParallelOptions ForPictures(CancellationToken ct) => Par(ct, Math.Clamp(Environment.ProcessorCount / 2, 2, 6));

    public void LoadInfo(IReadOnlyCollection<FileRecord> files, IProgress<Progress>? p = null, CancellationToken ct = default)
    {
        var json = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        int done = 0;
        Parallel.ForEach(files, Par(ct, 4), f =>
        {
            if (f.Info is null && f.IsMedia)
            {
                var sidecars = SidecarStamp(f, json, out var jsonPath);
                // Photos with sidecars are always re-read, since the sidecar can change on its own.
                if (sidecars || !catalog.Load(f).Info)
                {
                    if (!sidecars || !f.OnlineOnly) f.Info = MetadataReader.Read(f, jsonPath is null ? null : Takeout.Parse(jsonPath));
                    if (!f.OnlineOnly) catalog.Save(f, false, false);
                }
            }
            Report(p, "Reading photo details", Interlocked.Increment(ref done), files.Count);
        });
    }

    static bool SidecarStamp(FileRecord f, System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Dictionary<string, string>>> cache, out string? json)
    {
        var map = cache.GetOrAdd(f.Folder, d => new(() =>
        {
            try
            {
                var hasJson = Directory.EnumerateFiles(d, "*.json").Any();
                return hasJson ? Takeout.PairJson(Directory.EnumerateFiles(d)) : [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        })).Value;
        map.TryGetValue(f.Path, out json);
        return json is not null || File.Exists(f.Path + ".xmp") || File.Exists(Path.ChangeExtension(f.Path, ".xmp"));
    }

    /// <summary>Full SHA-256, only for files that share a size with another file in the comparison.</summary>
    public string? Sha(FileRecord f, CancellationToken ct = default)
    {
        if (f.Sha256 is not null || f.OnlineOnly) return f.Sha256;
        catalog.Load(f);
        if (f.Sha256 is null)
        {
            try { f.Sha256 = Hashing.Sha256(f.Path, ct); catalog.Save(f, false, false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        return f.Sha256;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, DateTime), string?> _quick = new();

    /// <summary>
    /// Byte for byte the same. Sizes first, then the first and last 64 KB, and only then the full SHA-256, so a whole
    /// file is read only when it is almost certainly a copy.
    /// </summary>
    public bool Identical(FileRecord a, FileRecord b, CancellationToken ct = default)
    {
        if (a.Size != b.Size || a.OnlineOnly || b.OnlineOnly) return false;
        if (Known(a) is { } x && Known(b) is { } y) return x == y;
        if (Quick(a) is not { } qa || qa != Quick(b)) return false;
        return Sha(a, ct) is { } sa && sa == Sha(b, ct);

        string? Known(FileRecord f) { if (f.Sha256 is null) catalog.Load(f); return f.Sha256; }
        string? Quick(FileRecord f) => _quick.GetOrAdd((f.Path, f.Size, f.ModifiedUtc), _ =>
        {
            try { return Hashing.Quick(f.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        });
    }

    /// <summary>Picture lengths, read from the file layout alone and remembered.</summary>
    public void LoadPictureLengths(IReadOnlyCollection<FileRecord> files, IProgress<Progress>? p = null, CancellationToken ct = default)
    {
        int done = 0;
        Parallel.ForEach(files, Par(ct, 4), f =>
        {
            if (f.IsMedia && !f.OnlineOnly && f.Size > 0 && f.PictureLength is null)
            {
                catalog.Load(f);
                if (f.PictureLength is null)
                {
                    try { f.PictureLength = Hashing.PictureLength(f.Path, ct) ?? -1; catalog.Save(f, false, false); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            Report(p, "Measuring picture data", Interlocked.Increment(ref done), files.Count);
        });
    }

    public void LoadImageHashes(IReadOnlyCollection<FileRecord> files, IProgress<Progress>? p = null, CancellationToken ct = default)
    {
        int done = 0;
        Parallel.ForEach(files, Par(ct), f =>
        {
            if (f.IsMedia && !f.OnlineOnly && f.ImageHash is null && !catalog.Load(f).Hashed)
            {
                try { (f.ImageHash, var length) = Hashing.Picture(f.Path, ct); f.PictureLength = length ?? -1; catalog.Save(f, true, false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            Report(p, "Comparing picture data", Interlocked.Increment(ref done), files.Count);
        });
    }

    /// <summary>
    /// Picture-data hashes, but only for files whose picture length equals that of a file on the other side. Equal pictures
    /// always have equal lengths, so nothing is missed. With one set, it compares the set with itself.
    /// </summary>
    public void LoadImageHashesWhereLengthsMeet(IReadOnlyCollection<FileRecord> a, IReadOnlyCollection<FileRecord>? b = null, IProgress<Progress>? p = null, CancellationToken ct = default)
    {
        var all = (b is null ? a : a.Concat(b)).Where(f => f.IsMedia && !f.OnlineOnly && f.Size > 0).Distinct().ToList();
        foreach (var f in all) { ct.ThrowIfCancellationRequested(); if (f.ImageHash is null && f.PictureLength is null) catalog.Load(f); }
        var open = all.Where(f => f.ImageHash is null && f.PictureLength is null).ToList();
        if (open.Count == 0) return; // every picture is already hashed or cannot be
        // Files hashed before lengths were kept have to be measured once to be compared by length. Opening a file costs
        // about as much as reading 2 MB of it, so when only a few new files need hashing, hashing them outright is quicker.
        long unmeasured = all.Count(f => f.ImageHash is not null && f.PictureLength is null);
        if (open.Sum(f => f.Size) < unmeasured * (2L << 20)) { LoadImageHashes(open, p, ct); return; }
        LoadPictureLengths(a, p, ct);
        if (b is not null) LoadPictureLengths(b, p, ct);
        static IEnumerable<FileRecord> Measured(IEnumerable<FileRecord> s) => s.Where(f => f.PictureLength > 0);
        var need = b is null
            ? Measured(a).GroupBy(f => f.PictureLength).Where(g => g.Count() > 1).SelectMany(g => g).ToList()
            : Meet(Measured(a), Measured(b));
        LoadImageHashes(need, p, ct);

        static List<FileRecord> Meet(IEnumerable<FileRecord> x, IEnumerable<FileRecord> y)
        {
            var (xs, ys) = (x.ToList(), y.ToList());
            var both = xs.Select(f => f.PictureLength).ToHashSet();
            both.IntersectWith(ys.Select(f => f.PictureLength));
            return xs.Concat(ys).Where(f => both.Contains(f.PictureLength)).Distinct().ToList();
        }
    }

    /// <summary>Picture-data hashes from the catalog only. Files without one are not opened.</summary>
    public void LoadKnownImageHashes(IReadOnlyCollection<FileRecord> files, CancellationToken ct = default)
    {
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsMedia && !f.OnlineOnly && f.ImageHash is null) catalog.Load(f);
        }
    }

    public void LoadVisuals(IReadOnlyCollection<FileRecord> files, IProgress<Progress>? p = null, CancellationToken ct = default)
    {
        int done = 0;
        Parallel.ForEach(files, ForPictures(ct), f =>
        {
            if (f.IsMedia && !f.OnlineOnly && f.Size > 0 && f.Visual is null && !catalog.Load(f).Visual)
            {
                f.Visual = Visual.Print(f, ct);
                catalog.Save(f, false, true);
            }
            Report(p, "Making visual fingerprints", Interlocked.Increment(ref done), files.Count);
        });
    }

    /// <summary>Fingerprints of the same moments of two videos. Slow to make, so only done for videos that might match, and remembered.</summary>
    public (byte[][] A, byte[][] B) Frames(FileRecord a, FileRecord b, CancellationToken ct = default)
    {
        if (a.Visual is null || b.Visual is null || a.Info?.DurationSeconds is not { } x || b.Info?.DurationSeconds is not { } y) return ([], []);
        double length = a.Visual.Frames is not null ? a.Visual.FramesFor : b.Visual.Frames is not null ? b.Visual.FramesFor : Math.Min(x, y);
        return (Of(a), Of(b));

        byte[][] Of(FileRecord f)
        {
            if (f.Visual!.Frames is null || f.Visual.FramesFor != length)
            {
                f.Visual = f.Visual with { Frames = VideoFrames.Prints(f, length, ct), FramesFor = length };
                catalog.Save(f, false, true);
            }
            return f.Visual.Frames;
        }
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, DateTime, string, long, DateTime, int), Visual.Similarity> _compared = new();

    /// <summary>Detailed comparison, remembered while the app runs: duplicate checks repeat after every change, mostly over the same photos.</summary>
    public Visual.Similarity? Compare(FileRecord a, FileRecord b, int quarters = 0)
    {
        var key = (a.Path, a.Size, a.ModifiedUtc, b.Path, b.Size, b.ModifiedUtc, quarters);
        if (_compared.TryGetValue(key, out var s)) return s;
        return Visual.Compare(a, b, quarters) is { } found ? _compared[key] = found : null;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, DateTime, string, long, DateTime), Difference.Agreement?> _agreed = new();

    /// <summary>Comparison for edited versions, remembered in the same way.</summary>
    public Difference.Agreement? Agree(FileRecord a, FileRecord b, CancellationToken ct) =>
        _agreed.GetOrAdd((a.Path, a.Size, a.ModifiedUtc, b.Path, b.Size, b.ModifiedUtc), _ =>
            Imaging.Load(a.Path, 512, a.Info?.Orientation ?? 1) is { } x && Imaging.Load(b.Path, 512, b.Info?.Orientation ?? 1) is { } y ? Difference.Agree(x, y, ct) : null);

    static void Report(IProgress<Progress>? p, string text, int done, int total)
    {
        if (p is not null && (done == total || done % 20 == 0)) p.Report(new(text, done, total));
    }
}
