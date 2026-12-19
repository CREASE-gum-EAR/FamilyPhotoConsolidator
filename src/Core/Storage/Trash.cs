using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace PhotoConsolidator.Core;

/// <summary>Deletes files in a way that can be undone, and puts them back.</summary>
public interface ITrash
{
    /// <summary>"Recycle Bin", or the holding folder that will be used.</summary>
    string Destination(string path, long size);
    /// <summary>Removes the file and returns where it now is.</summary>
    string Delete(string path);
    void Restore(string trashPath, string originalPath);
}

public sealed class Trash : ITrash
{
    public string Destination(string path, long size) =>
        HasRecycleBin(path, size) ? "Recycle Bin" : HoldingRoot(path);

    public string Delete(string path)
    {
        var info = new FileInfo(path);
        return HasRecycleBin(path, info.Length) ? Recycle(path) : Hold(path, HoldingRoot(path));
    }

    public void Restore(string trashPath, string originalPath)
    {
        if (!File.Exists(trashPath)) throw new FileNotFoundException("The deleted file is no longer there; the Recycle Bin or holding folder may have been emptied.", trashPath);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        File.Move(trashPath, originalPath, overwrite: false);
        // A holding folder that is empty again is removed, so nothing is left behind on the drive.
        var root = HoldingRoot(trashPath);
        if (PathRules.IsUnder(trashPath, root))
            for (var d = Path.GetDirectoryName(trashPath); d is not null && PathRules.IsUnder(d, root); d = Path.GetDirectoryName(d))
                try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d!).Any()) Directory.Delete(d!); else break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { break; }
        var name = Path.GetFileName(trashPath);
        if (name.StartsWith("$R", StringComparison.Ordinal))
        {
            var index = Path.Combine(Path.GetDirectoryName(trashPath)!, "$I" + name[2..]);
            try { File.Delete(index); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- holding folder ----

    public static string HoldingRoot(string path) => Path.Combine(Path.GetPathRoot(PathRules.Normalize(path))!, PathRules.HoldingFolderName);

    public static string Hold(string path, string holdingRoot)
    {
        path = PathRules.Normalize(path);
        var relative = path[Path.GetPathRoot(path)!.Length..].TrimStart('\\');
        var dest = Path.Combine(holdingRoot, relative);
        var stem = Path.Combine(Path.GetDirectoryName(dest)!, Path.GetFileNameWithoutExtension(dest));
        for (int n = 2; File.Exists(dest); n++) dest = $"{stem}_{n}{Path.GetExtension(path)}";
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(path, dest, overwrite: false);
        return dest;
    }

    // ---- Recycle Bin ----

    /// <summary>
    /// Windows silently deletes for good when a drive has no bin, when the bin is switched off, or when a file is too big for it.
    /// Any of those means the holding folder is used instead.
    /// </summary>
    static bool HasRecycleBin(string path, long size)
    {
        path = PathRules.Normalize(path);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length >= 255) return false;
        var root = Path.GetPathRoot(path)!;
        try { if (new DriveInfo(root).DriveType != DriveType.Fixed) return false; }
        catch (ArgumentException) { return false; }
        var sb = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(root, sb, sb.Capacity)) return false;
        var guid = System.Text.RegularExpressions.Regex.Match(sb.ToString(), @"\{[^}]+\}").Value;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + guid);
        if (key is null) return true; // never configured: Windows uses its normal limits
        if (key.GetValue("NukeOnDelete") is int n && n != 0) return false;
        return key.GetValue("MaxCapacity") is not int mb || size < (long)(uint)mb * 1024 * 1024;
    }

    static string Recycle(string path)
    {
        path = PathRules.Normalize(path);
        var op = new SHFILEOPSTRUCT
        {
            wFunc = 3,
            pFrom = path + "\0\0",
            // allow undo, no prompts, but do warn rather than silently delete for good
            fFlags = 0x40 | 0x10 | 0x4 | 0x400 | 0x4000
        };
        int rc = SHFileOperation(ref op);
        if (rc != 0 || op.fAnyOperationsAborted) throw new IOException($"Windows could not move the file to the Recycle Bin (code {rc}).");
        if (File.Exists(path)) throw new IOException("Windows reported success but the file is still there.");
        return FindInBin(path) ?? throw new IOException("The file was recycled but could not be found in the Recycle Bin afterwards.");
    }

    static string? FindInBin(string original)
    {
        var bin = Path.Combine(Path.GetPathRoot(original)!, "$Recycle.Bin", WindowsIdentity.GetCurrent().User!.Value);
        if (!Directory.Exists(bin)) return null;
        foreach (var f in new DirectoryInfo(bin).EnumerateFiles("$I*").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try
            {
                var b = File.ReadAllBytes(f.FullName);
                if (b.Length < 28) continue;
                string was = BitConverter.ToInt64(b, 0) == 2
                    ? Encoding.Unicode.GetString(b, 28, Math.Min(b.Length - 28, BitConverter.ToInt32(b, 24) * 2))
                    : Encoding.Unicode.GetString(b, 24, b.Length - 24);
                was = was.Split('\0')[0];
                if (!was.Equals(original, StringComparison.OrdinalIgnoreCase)) continue;
                var data = Path.Combine(bin, "$R" + f.Name[2..]);
                if (File.Exists(data)) return data;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder name, int length);
}
