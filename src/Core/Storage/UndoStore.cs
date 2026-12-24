using System.Runtime.InteropServices;
using System.Text;

namespace PhotoConsolidator.Core;

/// <summary>A place where the app keeps what Undo needs, with the files that were in it when it was measured.</summary>
public sealed record UndoLocation(string Folder, bool IsHolding, IReadOnlyList<FileInfo> Files)
{
    public long Size { get; } = Files.Sum(f => f.Length);
}

/// <param name="Offline">Holding folders the log knows of, on a drive or share that is not connected now.</param>
public sealed record UndoLocations(IReadOnlyList<UndoLocation> Found, IReadOnlyList<string> Offline)
{
    public long Size => Found.Sum(l => l.Size);
}

public sealed record ClearResult(int Files, long Bytes, int Failed, string? Problem, bool Cancelled);

/// <summary>
/// Finds, measures and clears what is kept for Undo: the saved originals of edited files in the app's own folder,
/// and the holding folders on drives without a Recycle Bin. The Recycle Bin itself belongs to Windows and is left alone.
/// </summary>
public static class UndoStore
{
    static readonly EnumerationOptions All = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>Looks on every connected drive, and on the network shares the log says files were deleted from.</summary>
    public static UndoLocations Find(Catalog catalog, CancellationToken ct = default)
    {
        var logged = catalog.HoldingFolders();
        var drives = DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => Trash.HoldingRoot(d.Name));
        return Measure(catalog.UndoFolder, drives.Concat(logged), ct);
    }

    internal static UndoLocations Measure(string undoFolder, IEnumerable<string> holdingFolders, CancellationToken ct = default)
    {
        var found = new List<UndoLocation>();
        var offline = new List<string>();
        // Only files this app writes itself, by name.
        var saved = Files(undoFolder, "*.bin", new EnumerationOptions(), ct);
        if (saved.Count > 0) found.Add(new(undoFolder, false, saved));
        // A share can be known both by its address and by a drive letter, and must be counted once.
        foreach (var h in holdingFolders.DistinctBy(NetworkPath, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(h))
            {
                if (!Directory.Exists(Path.GetPathRoot(h))) offline.Add(h);
                continue;
            }
            var files = Files(h, "*", All, ct);
            if (files.Count > 0) found.Add(new(h, true, files));
        }
        return new(found, offline);
    }

    static List<FileInfo> Files(string folder, string pattern, EnumerationOptions how, CancellationToken ct)
    {
        var list = new List<FileInfo>();
        try
        {
            if (Directory.Exists(folder))
                foreach (var f in new DirectoryInfo(folder).EnumerateFiles(pattern, how)) { ct.ThrowIfCancellationRequested(); list.Add(f); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // a drive that is pulled out now is measured again later
        return list;
    }

    /// <summary>Removes for good exactly the files that were measured and shown. Anything added since stays.</summary>
    public static ClearResult Clear(IReadOnlyList<UndoLocation> locations, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        int done = 0, failed = 0, total = locations.Sum(l => l.Files.Count);
        long bytes = 0;
        string? problem = null;
        foreach (var l in locations)
        {
            foreach (var f in l.Files)
            {
                if (ct.IsCancellationRequested) return new(done, bytes, failed, problem, true);
                if ((done + failed) % 20 == 0) progress?.Report(new("Clearing undo data", done + failed, total));
                try
                {
                    if (!PathRules.IsUnder(f.FullName, l.Folder)) throw new IOException("The file is not in the undo location.");
                    if (File.Exists(f.FullName))
                    {
                        // Deleted photos keep their read-only mark, which would stop them from being removed.
                        if (f.IsReadOnly) File.SetAttributes(f.FullName, FileAttributes.Normal);
                        File.Delete(f.FullName);
                    }
                    done++;
                    bytes += f.Length;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; problem ??= e.Message; }
            }
            if (l.IsHolding) RemoveEmptyFolders(l.Folder);
        }
        return new(done, bytes, failed, problem, false);
    }

    static void RemoveEmptyFolders(string root)
    {
        try
        {
            var folders = Directory.EnumerateDirectories(root, "*", All).Append(root).OrderByDescending(d => d.Length).ToList();
            foreach (var d in folders)
                if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // an empty folder that stays does no harm
    }

    /// <summary>P:\folder as \\server\share\folder when P: is a mapped drive; any other path as it is.</summary>
    static string NetworkPath(string path)
    {
        if (path.Length < 2 || path[1] != ':') return path;
        var sb = new StringBuilder(1024);
        int length = sb.Capacity;
        return WNetGetConnection(path[..2], sb, ref length) == 0 ? sb.ToString().TrimEnd('\\') + path[2..] : path;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    static extern int WNetGetConnection(string drive, StringBuilder remote, ref int length);
}
