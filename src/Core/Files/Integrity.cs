using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PhotoConsolidator.Core;

/// <summary>Notices files that were cut off partway, and reads files back from the drive itself.</summary>
public static class Integrity
{
    const string Cut = "cut off partway, so part of it is missing";

    /// <summary>What is wrong with a photo or video, or null when nothing was found. Reads only small parts of the file.</summary>
    public static string? Damage(string path)
    {
        try
        {
            using var s = Hashing.OpenRead(path);
            return FileTypes.TrueExtension(path) switch
            {
                ".jpg" or ".jpeg" or ".jpe" => Jpeg(s) ? null : Cut,
                ".png" => Png(s) ? null : Cut,
                ".webp" => Webp(s) ? null : Cut,
                ".heic" or ".heif" => Boxes(s, "meta") ? null : Cut,
                ".mp4" or ".mov" or ".m4v" or ".3gp" => Boxes(s, "moov") ? null : Cut,
                ".tif" or ".tiff" => TiffImage.Pieces(s) is { } t && t.Any(p => p.Offset + p.Length > s.Length) ? Cut : null,
                _ => null
            };
        }
        catch (EndOfStreamException) { return Cut; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // could not look, so no claim
    }

    /// <summary>
    /// Picture data in a JPEG never contains the end mark, so finding one after the start of the picture means it is complete.
    /// Files that are not JPEG at all are no concern of this check.
    /// </summary>
    static bool Jpeg(FileStream s)
    {
        if (s.ReadByte() != 0xFF || s.ReadByte() != 0xD8) return true;
        var two = new byte[2];
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) return false;
            if (b != 0xFF) return true; // unusual structure; leave the judgment to the decoder
            int marker;
            do marker = s.ReadByte(); while (marker == 0xFF);
            if (marker < 0) return false;
            if (marker == 0xD9) return true;
            if (marker is >= 0xD0 and <= 0xD8 or 0x01) continue;
            s.ReadExactly(two);
            long next = s.Position + BinaryPrimitives.ReadUInt16BigEndian(two) - 2;
            if (next > s.Length) return false;
            s.Position = next;
            if (marker == 0xDA) break;
        }
        // Nearly always in the last few bytes. Otherwise something was added behind the picture, so look at all of it.
        long start = s.Position;
        s.Position = Math.Max(start, s.Length - 65536);
        if (HasEnd(s)) return true;
        s.Position = start;
        return HasEnd(s);

        static bool HasEnd(Stream s)
        {
            var buf = new byte[1 << 18];
            bool ff = false;
            int n;
            while ((n = s.Read(buf)) > 0)
            {
                var part = buf.AsSpan(0, n);
                if (ff && part[0] == 0xD9) return true;
                if (part.IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) >= 0) return true;
                ff = part[^1] == 0xFF;
            }
            return false;
        }
    }

    static bool Png(FileStream s)
    {
        var head = new byte[8];
        s.ReadExactly(head);
        if (head[0] != 0x89 || head[1] != 'P') return true;
        while (true)
        {
            if (s.Length - s.Position < 12) return false;
            s.ReadExactly(head);
            long next = s.Position + BinaryPrimitives.ReadUInt32BigEndian(head) + 4;
            if (next > s.Length) return false;
            if (head.AsSpan(4).SequenceEqual("IEND"u8)) return true;
            s.Position = next;
        }
    }

    static bool Webp(FileStream s)
    {
        var head = new byte[12];
        s.ReadExactly(head);
        return !head.AsSpan(0, 4).SequenceEqual("RIFF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4)) + 8L <= s.Length;
    }

    /// <summary>HEIC, MP4 and MOV are a row of boxes that state their own size. The last one must end inside the file.</summary>
    static bool Boxes(FileStream s, string needed)
    {
        bool found = false, any = false;
        while (Box.Next(s) is { } b)
        {
            if (!any && !b.Type.All(c => c is >= ' ' and <= '~')) return true; // some other format under this name
            any = true;
            if (b.End > s.Length) return false;
            found |= b.Type == needed;
            s.Position = b.End;
        }
        return found || !any;
    }

    // ---- reading back from the drive ----

    /// <summary>
    /// SHA-256 of what is really stored. Windows answers most reads of a fresh copy from memory, which proves nothing
    /// about the drive, so this asks it to bypass that. Falls back to an ordinary read where a drive does not allow it.
    /// </summary>
    public static string Sha256FromDrive(string path, CancellationToken ct = default)
    {
        const FileOptions NoBuffering = (FileOptions)0x20000000;
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try { handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering); }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return Hashing.Sha256(path, ct); }
        using (handle)
        using (var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            const int Size = 1 << 20, Align = 4096; // direct reads need whole sectors, in memory as well as on the drive
            long length = RandomAccess.GetLength(handle), at = 0;
            unsafe
            {
                var buf = (byte*)NativeMemory.AlignedAlloc(Size, Align);
                try
                {
                    while (at < length)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = RandomAccess.Read(handle, new Span<byte>(buf, Size), at);
                        if (n <= 0) throw new IOException("The file could not be read back completely.");
                        h.AppendData(new ReadOnlySpan<byte>(buf, n));
                        at += n;
                        if (at < length && n % Align != 0) throw new IOException("The file could not be read back completely.");
                    }
                }
                finally { NativeMemory.AlignedFree(buf); }
            }
            return Convert.ToHexString(h.GetHashAndReset());
        }
    }
}

/// <summary>One box of the MP4 and HEIC family of files.</summary>
readonly record struct Box(string Type, long Body, long End)
{
    public static Box? Next(Stream s, long? limit = null)
    {
        long start = s.Position, end = limit ?? s.Length;
        if (end - start < 8) return null;
        Span<byte> head = stackalloc byte[8];
        s.ReadExactly(head);
        long size = BinaryPrimitives.ReadUInt32BigEndian(head);
        var type = System.Text.Encoding.Latin1.GetString(head[4..]);
        if (size == 1)
        {
            s.ReadExactly(head);
            size = (long)Math.Min(long.MaxValue / 2, BinaryPrimitives.ReadUInt64BigEndian(head));
        }
        else if (size == 0) size = end - start;
        return size < s.Position - start ? null : new(type, s.Position, start + size);
    }
}

/// <summary>Finds the picture inside a HEIC file, apart from the tags stored beside it.</summary>
static class HeicImage
{
    public static bool Hash(Stream s, IncrementalHash h, Func<long, bool> copy)
    {
        byte[]? meta = null;
        var extras = new List<Box>();
        while (Box.Next(s) is { } b)
        {
            if (b.End > s.Length) return false;
            if (b.Type == "moov") return false; // a sequence rather than a still picture
            if (b.Type == "meta")
            {
                if (meta is not null || b.End - b.Body is < 4 or > 64 << 20) return false;
                meta = new byte[b.End - b.Body];
                s.Position = b.Body;
                s.ReadExactly(meta);
            }
            else if (b.Type is not ("ftyp" or "mdat" or "free" or "skip" or "wide" or "uuid")) extras.Add(b);
            s.Position = b.End;
        }
        if (meta is null) return false;

        var m = new MemoryStream(meta) { Position = 4 };
        var parts = new Dictionary<string, (int At, int Length)>();
        while (Box.Next(m) is { } b) { if (b.End > meta.Length) return false; parts[b.Type] = ((int)b.Body, (int)(b.End - b.Body)); m.Position = b.End; }
        if (!parts.TryGetValue("iinf", out var iinf) || !parts.TryGetValue("iloc", out var iloc)) return false;
        var types = Types(meta, iinf);
        if (types is null || Places(meta, iloc) is not { } places) return false;

        // How the picture is put together and turned belongs to it; which file offset it has does not.
        if (parts.TryGetValue("iprp", out var iprp)) h.AppendData(meta, iprp.At, iprp.Length);
        bool any = false;
        foreach (var (id, type) in types.OrderBy(t => t.Key))
        {
            if (type is "Exif" or "mime" or "uri ") continue;
            if (!places.TryGetValue(id, out var where)) continue;
            h.AppendData(System.Text.Encoding.Latin1.GetBytes($"{type}{id}"));
            foreach (var (method, offset, length) in where)
            {
                if (method == 1)
                {
                    if (!parts.TryGetValue("idat", out var idat) || offset + length > idat.Length) return false;
                    h.AppendData(meta, idat.At + (int)offset, (int)length);
                }
                else if (method == 0)
                {
                    if (offset + length > s.Length) return false;
                    s.Position = offset;
                    if (!copy(length)) return false;
                    any |= length > 0;
                }
                else return false;
            }
        }
        foreach (var b in extras) { h.AppendData(System.Text.Encoding.Latin1.GetBytes(b.Type)); s.Position = b.Body; if (!copy(b.End - b.Body)) return false; }
        return any;
    }

    static Dictionary<uint, string>? Types(byte[] d, (int At, int Length) box)
    {
        var result = new Dictionary<uint, string>();
        var s = new MemoryStream(d, box.At, box.Length);
        int version = s.ReadByte();
        s.Position = version == 0 ? 6 : 8;
        while (Box.Next(s) is { } b)
        {
            if (b.Type == "infe")
            {
                var e = d.AsSpan(box.At + (int)b.Body, (int)(b.End - b.Body));
                if (e[0] is not (2 or 3)) return null;
                uint id = e[0] == 2 ? BinaryPrimitives.ReadUInt16BigEndian(e[4..]) : BinaryPrimitives.ReadUInt32BigEndian(e[4..]);
                result[id] = System.Text.Encoding.Latin1.GetString(e.Slice(e[0] == 2 ? 8 : 10, 4));
            }
            s.Position = b.End;
        }
        return result;
    }

    static Dictionary<uint, List<(int Method, long Offset, long Length)>>? Places(byte[] d, (int At, int Length) box)
    {
        int at = box.At, end = box.At + box.Length;
        long Read(int bytes)
        {
            if (at + bytes > end) throw new EndOfStreamException();
            ulong v = 0;
            for (int i = 0; i < bytes; i++) v = v << 8 | d[at++];
            return (long)v;
        }
        int version = (int)Read(1);
        Read(3);
        if (version > 2) return null;
        int sizes = (int)Read(2), offsetSize = sizes >> 12, lengthSize = sizes >> 8 & 15, baseSize = sizes >> 4 & 15, indexSize = version > 0 ? sizes & 15 : 0;
        long count = Read(version < 2 ? 2 : 4);
        var result = new Dictionary<uint, List<(int, long, long)>>();
        for (long i = 0; i < count; i++)
        {
            uint id = (uint)Read(version < 2 ? 2 : 4);
            int method = version > 0 ? (int)Read(2) & 15 : 0;
            Read(2);
            long start = Read(baseSize);
            var list = new List<(int, long, long)>();
            for (long n = Read(2); n > 0; n--)
            {
                Read(indexSize);
                long offset = start + Read(offsetSize), length = Read(lengthSize);
                if (offset < 0 || length < 0) return null;
                list.Add((method, offset, length));
            }
            result[id] = list;
        }
        return result;
    }
}

/// <summary>Finds the strips or tiles that hold the picture in a TIFF file.</summary>
static class TiffImage
{
    public readonly record struct Piece(long Offset, long Length);

    // Size, depth, compression, color model, sample layout, predictor, color map, tile size, JPEG tables, sample format.
    static readonly HashSet<int> Shape = [256, 257, 258, 259, 262, 266, 277, 278, 284, 317, 320, 322, 323, 338, 339, 347, 530, 532];

    public static List<Piece>? Pieces(Stream s, IncrementalHash? shape = null)
    {
        var head = new byte[8];
        s.Position = 0;
        s.ReadExactly(head);
        bool little = head[0] == 'I' && head[1] == 'I';
        if (!little && !(head[0] == 'M' && head[1] == 'M')) return null;
        int U16(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
        long U32(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
        if (U16(head.AsSpan(2)) != 42) return null; // very large TIFFs have another layout
        var result = new List<Piece>();
        var seen = new HashSet<long>();
        long at = U32(head.AsSpan(4));
        while (at != 0)
        {
            if (!seen.Add(at) || seen.Count > 1000) return null;
            if (at + 2 > s.Length) throw new EndOfStreamException();
            s.Position = at;
            s.ReadExactly(head.AsSpan(0, 2));
            var entries = new byte[U16(head) * 12 + 4];
            s.ReadExactly(entries);
            long[] offsets = [], lengths = [];
            for (int i = 0; i + 4 < entries.Length; i += 12)
            {
                int tag = U16(entries.AsSpan(i)), type = U16(entries.AsSpan(i + 2));
                long count = U32(entries.AsSpan(i + 4));
                bool place = tag is 273 or 279 or 324 or 325;
                if (!place && (shape is null || !Shape.Contains(tag))) continue;
                int size = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 => 4, 5 or 10 or 12 => 8, _ => 0 };
                if (size == 0 || count * size > 64 << 20) return null;
                var v = new byte[count * size];
                if (v.Length <= 4) entries.AsSpan(i + 8, v.Length).CopyTo(v);
                else { s.Position = U32(entries.AsSpan(i + 8)); s.ReadExactly(v); }
                if (!place) { shape!.AppendData(BitConverter.GetBytes(tag)); shape.AppendData(v); continue; }
                if (size is not (2 or 4)) return null;
                var numbers = new long[count];
                for (int n = 0; n < count; n++) numbers[n] = size == 2 ? U16(v.AsSpan(n * 2)) : U32(v.AsSpan(n * 4));
                if (tag is 273 or 324) offsets = numbers; else lengths = numbers;
            }
            if (offsets.Length != lengths.Length) return null;
            for (int i = 0; i < offsets.Length; i++) result.Add(new(offsets[i], lengths[i]));
            at = U32(entries.AsSpan(entries.Length - 4));
        }
        return result;
    }
}
