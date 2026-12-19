using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PhotoConsolidator.Core;

public static class Hashing
{
    const int BufferSize = 1 << 20;

    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);

    public static string Sha256(string path, CancellationToken ct = default, Action<long>? progress = null)
    {
        using var s = OpenRead(path);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[BufferSize];
        int n;
        while ((n = s.Read(buf)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            h.AppendData(buf, 0, n);
            progress?.Invoke(n);
        }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    /// <summary>
    /// Hash of the picture or media data with metadata left out, so a photo still matches after its tags change.
    /// Returns null for formats where the two cannot be separated safely; those only match exactly or visually.
    /// </summary>
    public static string? ImageData(string path, CancellationToken ct = default) => Picture(path, false, ct).Hash;

    /// <summary>
    /// How many bytes of picture data <see cref="ImageData"/> reads, found from the file's layout without reading the picture
    /// itself. Two files can only have the same picture if this agrees, so it decides which ones are worth hashing.
    /// Null where the picture cannot be separated from the tags.
    /// </summary>
    public static long? PictureLength(string path, CancellationToken ct = default) => Picture(path, true, ct).Length;

    /// <summary>Hash and length together, for when the picture is read anyway.</summary>
    public static (string? Hash, long? Length) Picture(string path, CancellationToken ct = default) => Picture(path, false, ct);

    static (string? Hash, long? Length) Picture(string path, bool lengthOnly, CancellationToken ct)
    {
        try
        {
            // Measuring reads only the headers, so a small buffer: a large one would read much of the picture anyway.
            using var s = lengthOnly ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 << 10, FileOptions.RandomAccess) : OpenRead(path);
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length = 0;
            bool Copy(long n)
            {
                if (n < 0) return false;
                length += n;
                if (!lengthOnly) return CopyBytes(s, h, n, ct);
                if (s.Position + n > s.Length) return false;
                s.Seek(n, SeekOrigin.Current);
                return true;
            }
            var ok = FileTypes.TrueExtension(path) switch
            {
                ".jpg" or ".jpeg" or ".jpe" => Jpeg(s, h, Copy),
                ".png" => Png(s, h, Copy),
                ".mp4" or ".mov" or ".m4v" or ".3gp" => Mp4(s, Copy),
                ".heic" or ".heif" => HeicImage.Hash(s, h, Copy),
                ".tif" or ".tiff" => Tiff(s, h, Copy),
                _ => false
            };
            return ok ? (lengthOnly ? null : Convert.ToHexString(h.GetHashAndReset()), length) : (null, null);
        }
        // Damaged file: no claim about its content.
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or IndexOutOfRangeException or OverflowException) { return (null, null); }
    }

    const int QuickPart = 64 << 10;

    /// <summary>
    /// A fast first look: the first and last 64 KB of a file. Files that differ there are different. Files that agree are
    /// only called identical once their full SHA-256 agrees too.
    /// </summary>
    public static string Quick(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        var buf = new byte[(int)Math.Min(2L * QuickPart, s.Length)];
        if (s.Length <= 2L * QuickPart) s.ReadExactly(buf);
        else { s.ReadExactly(buf, 0, QuickPart); s.Position = s.Length - QuickPart; s.ReadExactly(buf, QuickPart, QuickPart); }
        return Convert.ToHexString(SHA256.HashData(buf));
    }

    static bool Jpeg(Stream s, IncrementalHash h, Func<long, bool> copy)
    {
        if (s.ReadByte() != 0xFF || s.ReadByte() != 0xD8) return false;
        var two = new byte[2];
        while (true)
        {
            int b = s.ReadByte();
            if (b != 0xFF) return false;
            int marker;
            do marker = s.ReadByte(); while (marker == 0xFF);
            if (marker < 0) return false;
            if (marker is >= 0xD0 and <= 0xD9 or 0x01) return false; // unexpected before the picture data
            s.ReadExactly(two);
            int len = BinaryPrimitives.ReadUInt16BigEndian(two) - 2;
            if (len < 0) return false;
            bool metadata = marker is >= 0xE0 and <= 0xEF or 0xFE;
            if (metadata) { s.Seek(len, SeekOrigin.Current); continue; }
            var seg = new byte[len];
            s.ReadExactly(seg);
            h.AppendData([0xFF, (byte)marker]);
            h.AppendData(seg);
            if (marker == 0xDA) return copy(s.Length - s.Position); // picture data to the end, including any motion-photo video
        }
    }

    static bool Png(Stream s, IncrementalHash h, Func<long, bool> copy)
    {
        Span<byte> sig = stackalloc byte[8];
        s.ReadExactly(sig);
        if (!sig.SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return false;
        var head = new byte[8];
        while (s.Position < s.Length)
        {
            s.ReadExactly(head);
            long len = BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
            if (type is "tEXt" or "iTXt" or "zTXt" or "eXIf" or "tIME") { s.Seek(len + 4, SeekOrigin.Current); continue; }
            h.AppendData(head, 4, 4);
            if (!copy(len)) return false;
            s.Seek(4, SeekOrigin.Current);
            if (type == "IEND") return true;
        }
        return false;
    }

    static bool Mp4(Stream s, Func<long, bool> copy)
    {
        bool any = false;
        var head = new byte[16];
        while (s.Position + 8 <= s.Length)
        {
            long start = s.Position;
            s.ReadExactly(head, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
            long header = 8;
            if (size == 1) { s.ReadExactly(head, 8, 8); size = (long)BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(8)); header = 16; }
            else if (size == 0) size = s.Length - start;
            if (size < header || start + size > s.Length) return false;
            if (type == "mdat")
            {
                if (!copy(size - header)) return false;
                any |= size > header;
            }
            s.Position = start + size;
        }
        return any;
    }

    static bool Tiff(Stream s, IncrementalHash h, Func<long, bool> copy)
    {
        if (TiffImage.Pieces(s, h) is not { Count: > 0 } pieces) return false;
        foreach (var p in pieces)
        {
            if (p.Offset + p.Length > s.Length) return false;
            s.Position = p.Offset;
            if (!copy(p.Length)) return false;
        }
        return true;
    }

    static bool CopyBytes(Stream s, IncrementalHash h, long count, CancellationToken ct)
    {
        var buf = new byte[(int)Math.Min(BufferSize, Math.Max(1, count))];
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = s.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n == 0) return false;
            h.AppendData(buf, 0, n);
            count -= n;
        }
        return true;
    }
}
