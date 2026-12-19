using System.Text;
using System.Text.RegularExpressions;

namespace PhotoConsolidator.Core;

/// <summary>
/// Finds the films of a video DVD, either in a disc image (.iso) or in a folder with the files of the disc.
/// A film is stored in parts of 1 GB: VTS_01_1.VOB, VTS_01_2.VOB and so on. VTS_01_0.VOB and VIDEO_TS.VOB hold menus.
/// </summary>
public static partial class Dvd
{
    const int Sector = 2048;

    [GeneratedRegex(@"^VTS_(\d\d)_(\d)\.(VOB|IFO|BUP)$", RegexOptions.IgnoreCase)]
    private static partial Regex SetFile();

    [GeneratedRegex(@"^(VIDEO_TS|VTS_\d\d_\d)\.(VOB|IFO|BUP)$", RegexOptions.IgnoreCase)]
    private static partial Regex AnyFile();

    public static bool IsImage(string path) => Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase);

    /// <summary>One of the files a DVD consists of: film, menu or index.</summary>
    public static bool IsFile(string path) => AnyFile().IsMatch(Path.GetFileName(path));

    static Match Set(string path) => SetFile().Match(Path.GetFileName(path));

    /// <summary>For any file of one film, its first part, which stands for the whole film. Null if this is not a file of a film.</summary>
    public static string? FirstPart(string path) =>
        Set(path) is { Success: true } m ? Path.Combine(Path.GetDirectoryName(path)!, $"VTS_{m.Groups[1].Value}_1.VOB") : null;

    /// <summary>Whether this is only a piece: a later part of a film, or a menu. On its own it says nothing about the film.</summary>
    public static bool IsPiece(string path) =>
        path.EndsWith(".VOB", StringComparison.OrdinalIgnoreCase) && IsFile(path) && !(Set(path) is { Success: true } m && (m.Groups[2].Value == "1" || m.Groups[2].Value != "0" && !File.Exists(FirstPart(path))));

    /// <summary>All parts of the film that starts with this file, or just the file itself.</summary>
    public static List<string> Parts(string path)
    {
        var parts = new List<string> { path };
        if (Set(path) is { Success: true } m && m.Groups[2].Value == "1" && path.EndsWith(".VOB", StringComparison.OrdinalIgnoreCase))
            for (int n = 2; n <= 9; n++)
            {
                var next = Path.Combine(Path.GetDirectoryName(path)!, $"VTS_{m.Groups[1].Value}_{n}.VOB");
                if (!File.Exists(next)) break;
                parts.Add(next);
            }
        return parts;
    }

    /// <summary>What FFmpeg has to open: the file itself, all parts of a film, or just the film within a disc image. Null when the image holds no such film.</summary>
    /// <param name="film">Number of the film within a disc image; 0 for the longest.</param>
    public static string? Input(string path, int film = 0)
    {
        if (IsImage(path)) return InImage(path, film) is { } f ? $"subfile,,start,{f.Start},end,{f.End},,:{path}" : null;
        var parts = Parts(path);
        return parts.Count == 1 ? path : "concat:" + string.Join("|", parts);
    }

    /// <summary>Size of the whole film.</summary>
    public static long Size(string path, int film = 0) =>
        IsImage(path) ? InImage(path, film) is { } f ? f.End - f.Start : 0 : Parts(path).Sum(p => new FileInfo(p).Length);

    /// <summary>The folder the DVD is known by. Its files are often in a folder that is only called VIDEO_TS.</summary>
    public static string Home(string file)
    {
        var d = Path.GetDirectoryName(file)!;
        return Path.GetFileName(d).Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(d) is { } above ? above : d;
    }

    /// <param name="Path">The disc image, or the first part of the film.</param>
    /// <param name="Number">Which film of the DVD it is.</param>
    public sealed record Film(string Path, int Number, long Size)
    {
        public string Dvd => IsImage(Path) ? Path : Home(Path);
    }

    /// <summary>All films of the DVD this file belongs to, in the order of the disc.</summary>
    public static List<Film> Films(string path)
    {
        if (IsImage(path)) return ImageFilms(path).OrderBy(f => f.Number).Select(f => new Film(path, f.Number, f.End - f.Start)).ToList();
        if (!IsFile(path)) return [];
        try
        {
            return Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "VTS_*_1.VOB").Where(f => Set(f).Success).Order(StringComparer.OrdinalIgnoreCase)
                .Select(f => new Film(f, int.Parse(Set(f).Groups[1].Value), Size(f))).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>What has to go when these films are no longer wanted: their own files, and the menus and index once no film is left.</summary>
    public static List<string> FilesOf(IReadOnlyCollection<string> films)
    {
        var list = films.Where(f => !IsFile(f)).ToList();
        foreach (var dvd in films.Where(IsFile).GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            var gone = dvd.Select(f => Set(f).Groups[1].Value).ToHashSet();
            var all = Directory.EnumerateFiles(dvd.Key).Where(f => IsFile(f) || f.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) && IsFile(f[..^4])).ToList();
            static string Number(string f) => Set(f.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ? f[..^4] : f).Groups[1].Value;
            bool none = Films(dvd.First()).All(f => gone.Contains(Number(f.Path)));
            list.AddRange(all.Where(f => none || gone.Contains(Number(f))));
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---- inside a disc image ----

    static (long Start, long End)? InImage(string path, int film)
    {
        var found = ImageFilms(path).Where(f => film == 0 || f.Number == film).ToList();
        return found.Count == 0 ? null : (found[0].Start, found[0].End);
    }

    /// <summary>Where the films lie in the image, longest first. The parts of a film follow each other directly.</summary>
    static List<(int Number, long Start, long End)> ImageFilms(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = Read(s, 16, Sector);
            if (Encoding.ASCII.GetString(head, 1, 5) != "CD001") return [];
            var video = List(s, BitConverter.ToUInt32(head, 158), BitConverter.ToUInt32(head, 166)).FirstOrDefault(f => f.Folder && f.Name.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase));
            if (video is null) return [];
            return List(s, video.Start / Sector, (uint)video.Size)
                .Where(f => !f.Folder && f.Name.EndsWith(".VOB", StringComparison.OrdinalIgnoreCase) && Set(f.Name) is { Success: true } m && m.Groups[2].Value != "0")
                .GroupBy(f => int.Parse(Set(f.Name).Groups[1].Value))
                .Select(g => (Number: g.Key, Start: g.Min(f => f.Start), End: g.Max(f => f.Start + f.Size), Size: g.Sum(f => f.Size)))
                .Where(f => f.End <= s.Length && f.End - f.Start < f.Size + 16L * Sector) // in one piece, as the DVD standard asks
                .OrderByDescending(f => f.Size).Select(f => (f.Number, f.Start, f.End)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    sealed record Entry(string Name, long Start, long Size, bool Folder);

    static byte[] Read(FileStream s, long sector, int length)
    {
        var b = new byte[length];
        s.Position = sector * Sector;
        s.ReadExactly(b);
        return b;
    }

    static List<Entry> List(FileStream s, long sector, uint length)
    {
        var list = new List<Entry>();
        if (length is 0 or > 1 << 20) return list;
        var d = Read(s, sector, (int)length);
        for (int i = 0; i + 34 <= d.Length;)
        {
            int size = d[i], name = d[i + 32];
            if (size == 0) { i = (i / Sector + 1) * Sector; continue; } // records never cross into the next sector
            if (size < 34 || i + 33 + name > d.Length) break;
            list.Add(new(Encoding.ASCII.GetString(d, i + 33, name).Split(';')[0], BitConverter.ToUInt32(d, i + 2) * (long)Sector, BitConverter.ToUInt32(d, i + 10), (d[i + 25] & 2) != 0));
            i += size;
        }
        return list;
    }
}
