using System.IO.Compression;

namespace PhotoConsolidator.Core;

/// <summary>
/// What is needed to turn an edited file back into the exact original: the stretch of bytes that differs.
/// Editing tags leaves the picture data alone, so this is usually a few kilobytes.
/// </summary>
public static class FilePatch
{
    const int Magic = 0x31435046;

    public sealed record Header(long Prefix, long Suffix, string OriginalSha, string EditedSha, DateTime ModifiedUtc, DateTime CreatedUtc);

    public static void Create(string original, string edited, string patchFile)
    {
        var (shaA, shaB) = (Hashing.Sha256(original), Hashing.Sha256(edited));
        using var a = Hashing.OpenRead(original);
        using var b = Hashing.OpenRead(edited);
        long prefix = CommonPrefix(a, b);
        long suffix = CommonSuffix(a, b, Math.Min(a.Length, b.Length) - prefix);
        Directory.CreateDirectory(Path.GetDirectoryName(patchFile)!);
        using var f = new FileStream(patchFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        using (var w = new BinaryWriter(f, System.Text.Encoding.UTF8, true))
        {
            w.Write(Magic); w.Write(prefix); w.Write(suffix); w.Write(shaA); w.Write(shaB);
            w.Write(File.GetLastWriteTimeUtc(original).Ticks); w.Write(File.GetCreationTimeUtc(original).Ticks);
        }
        using (var z = new DeflateStream(f, CompressionLevel.Fastest, true))
        {
            a.Position = prefix;
            Copy(a, z, a.Length - prefix - suffix);
        }
        f.Flush(flushToDisk: true);
    }

    public static Header Read(string patchFile) { using var f = File.OpenRead(patchFile); return ReadHeader(f); }

    static Header ReadHeader(Stream f)
    {
        using var r = new BinaryReader(f, System.Text.Encoding.UTF8, true);
        if (r.ReadInt32() != Magic) throw new IOException("The undo information is damaged.");
        return new(r.ReadInt64(), r.ReadInt64(), r.ReadString(), r.ReadString(), new(r.ReadInt64(), DateTimeKind.Utc), new(r.ReadInt64(), DateTimeKind.Utc));
    }

    /// <summary>Rebuilds the original beside the edited file and checks that it is identical to what it was.</summary>
    public static Header Rebuild(string edited, string patchFile, string dest)
    {
        Header h;
        using (var f = File.OpenRead(patchFile))
        {
            h = ReadHeader(f);
            using var b = Hashing.OpenRead(edited);
            using var o = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            Copy(b, o, h.Prefix);
            using (var z = new DeflateStream(f, CompressionMode.Decompress, true)) z.CopyTo(o);
            b.Position = b.Length - h.Suffix;
            Copy(b, o, h.Suffix);
            o.Flush(flushToDisk: true);
        }
        if (Hashing.Sha256(dest) != h.OriginalSha) throw new IOException("The original could not be rebuilt exactly, so the file was left as it is.");
        return h;
    }

    static void Copy(Stream from, Stream to, long count)
    {
        var buf = new byte[1 << 20];
        while (count > 0)
        {
            int n = from.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n == 0) throw new EndOfStreamException();
            to.Write(buf, 0, n);
            count -= n;
        }
    }

    static long CommonPrefix(Stream a, Stream b)
    {
        var (x, y) = (new byte[1 << 20], new byte[1 << 20]);
        long total = 0, max = Math.Min(a.Length, b.Length);
        while (total < max)
        {
            int n = (int)Math.Min(x.Length, max - total);
            a.ReadExactly(x, 0, n); b.ReadExactly(y, 0, n);
            int same = x.AsSpan(0, n).CommonPrefixLength(y.AsSpan(0, n));
            total += same;
            if (same < n) break;
        }
        return total;
    }

    static long CommonSuffix(Stream a, Stream b, long max)
    {
        var (x, y) = (new byte[1 << 20], new byte[1 << 20]);
        long total = 0;
        while (total < max)
        {
            int n = (int)Math.Min(x.Length, max - total);
            a.Position = a.Length - total - n; b.Position = b.Length - total - n;
            a.ReadExactly(x, 0, n); b.ReadExactly(y, 0, n);
            int i = n;
            while (i > 0 && x[i - 1] == y[i - 1]) i--;
            total += n - i;
            if (i > 0) break;
        }
        return total;
    }
}
