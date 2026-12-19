namespace PhotoConsolidator.Core;

public sealed record ScanProblem(string Path, string Message);

/// <summary>Lists files without opening them. Never follows links and never enters the holding folder.</summary>
public static class Scanner
{
    const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
    const FileAttributes RecallOnOpen = (FileAttributes)0x40000;

    public static bool IsOnlineOnly(FileAttributes a) =>
        (a & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;

    /// <summary>A junction or symbolic link. OneDrive placeholders are also reparse points but are not links.</summary>
    public static bool IsLink(FileSystemInfo i) =>
        (i.Attributes & FileAttributes.ReparsePoint) != 0 && i.LinkTarget is not null;

    public static FileRecord? Describe(string path)
    {
        var fi = new FileInfo(path);
        return fi.Exists ? Describe(fi) : null;
    }

    public static FileRecord Describe(FileInfo fi) => new()
    {
        Path = fi.FullName,
        Size = fi.Length,
        ModifiedUtc = fi.LastWriteTimeUtc,
        CreatedUtc = fi.CreationTimeUtc,
        Kind = FileTypes.KindOf(fi.FullName),
        OnlineOnly = IsOnlineOnly(fi.Attributes)
    };

    public static IEnumerable<FileRecord> Files(string folder, bool recursive, IList<ScanProblem>? problems = null, CancellationToken ct = default)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(folder));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            FileSystemInfo[] entries;
            try { entries = dir.GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems?.Add(new(dir.FullName, e.Message));
                continue;
            }
            foreach (var e in entries)
            {
                if (IsLink(e)) { problems?.Add(new(e.FullName, "Link, not followed")); continue; }
                if (e is DirectoryInfo d)
                {
                    if (recursive && !IsHiddenSystem(d)) pending.Push(d);
                }
                else if (e is FileInfo f && !f.Name.Contains(PathRules.PartialMarker))
                {
                    FileRecord? r = null;
                    try { r = Describe(f); }
                    catch (IOException ex) { problems?.Add(new(f.FullName, ex.Message)); }
                    if (r is not null) yield return r;
                }
            }
        }
    }

    public static bool IsHiddenSystem(DirectoryInfo d) =>
        d.Name.Equals(PathRules.HoldingFolderName, StringComparison.OrdinalIgnoreCase) ||
        d.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
        d.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);
}
