using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PhotoConsolidator.Core;

public sealed class PaneState
{
    public string? Folder { get; set; }
    public bool Thumbnails { get; set; }
    public double ThumbnailSize { get; set; } = 120;
    public string SortColumn { get; set; } = "Name";
    public bool SortDescending { get; set; }
    public double PreviewHeight { get; set; } = 220;
    public List<ColumnState> Columns { get; set; } = [];
    /// <summary>Which change to the default columns has been applied to the saved ones. 1: GPS beside Status, and Status narrower.</summary>
    public int ColumnLayout { get; set; }
}

public sealed record ColumnState(string Key, double Width, bool Visible);

/// <summary>Named settings for Sort and Rename. They only fill in the form; nothing ever runs by itself.</summary>
public sealed record SortPreset(string Name, List<string> Levels, string MonthFormat, bool UseUncertainDates);
public sealed record RenamePreset(string Name, string Pattern, string Find, string ReplaceWith, LetterCase Case);

/// <summary>Which rows the panes show during a dry run.</summary>
public enum PreviewRows { All, Affected, Attention }

public sealed class AppState
{
    public double FontSize { get; set; } = 13;
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 1400;
    public double Height { get; set; } = 850;
    public bool Maximized { get; set; }
    public double OverlayLeft { get; set; } = double.NaN;
    public double OverlayTop { get; set; } = double.NaN;
    public double OverlayWidth { get; set; } = 900;
    public double OverlayHeight { get; set; } = 620;
    public PaneState LeftPane { get; set; } = new();
    public PaneState RightPane { get; set; } = new();
    public string RenamePattern { get; set; } = "{date}_{time}_{name}";
    public List<string> SortLevels { get; set; } = ["Year"];
    /// <summary>Default time zone for date edits; empty means the one Windows uses.</summary>
    public string TimeZone { get; set; } = "";
    /// <summary>Another address for street map pictures, with {z}, {x} and {y}. Empty uses OpenStreetMap.</summary>
    public string StreetMapUrl { get; set; } = "";
    public List<SortPreset> SortPresets { get; set; } = [];
    public List<RenamePreset> RenamePresets { get; set; } = [];
    public Strictness Strictness { get; set; } = Strictness.Normal;
    /// <summary>Last choices in the start window of Check this collection for duplicates.</summary>
    public CheckDepth CheckDepth { get; set; } = CheckDepth.SamePicture;
    public DuplicateOrder DuplicateOrder { get; set; } = DuplicateOrder.FolderPath;
    public PreviewRows PreviewRows { get; set; }
}

/// <summary>Everything the app remembers lives in one AppData folder; the app's own folder is never written to.</summary>
public sealed class StateStore(string folder)
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FamilyPhotoConsolidator");

    public string Folder => folder;
    public string CatalogPath => Path.Combine(folder, "catalog.db");
    public string BackupFolder => Path.Combine(folder, "Backups");
    string StateFile => Path.Combine(folder, "state.json");

    public AppState Load()
    {
        foreach (var f in new[] { StateFile, StateFile + ".bak" })
            try { if (File.Exists(f)) return JsonSerializer.Deserialize<AppState>(File.ReadAllText(f), Json) ?? new(); }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return new();
    }

    /// <summary>Written to a new file first, so a crash cannot leave a half-written one.</summary>
    public void Save(AppState s)
    {
        Directory.CreateDirectory(folder);
        var temp = StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(s, Json));
        if (File.Exists(StateFile)) File.Replace(temp, StateFile, StateFile + ".bak"); else File.Move(temp, StateFile);
    }

    /// <summary>One backup a day of marks, ignored duplicates and undo history; the last ten are kept.</summary>
    public void BackupDaily(Catalog catalog)
    {
        Directory.CreateDirectory(BackupFolder);
        var today = Path.Combine(BackupFolder, $"catalog-{DateTime.Now:yyyy-MM-dd}.db");
        if (File.Exists(today)) return;
        catalog.Backup(today);
        if (File.Exists(StateFile)) File.Copy(StateFile, Path.ChangeExtension(today, ".json"), true); // holds the presets
        foreach (var old in Directory.GetFiles(BackupFolder, "catalog-*.db").OrderDescending().Skip(10)) { File.Delete(old); File.Delete(Path.ChangeExtension(old, ".json")); }
    }

    // ---- export and import ----

    const string CatalogEntry = "catalog.db", StateEntry = "state.json", UndoPrefix = "Undo/";
    string Staging => Path.Combine(folder, "Import");

    /// <summary>Puts everything that cannot be rebuilt by rescanning into one file: folder marks, ignored duplicates, undo history, presets and settings.</summary>
    public void Export(Catalog catalog, AppState state, string file)
    {
        Save(state);
        var copy = Path.Combine(folder, "export.tmp.db");
        var temp = file + ".tmp";
        try
        {
            catalog.Backup(copy);
            using (var zip = ZipFile.Open(temp, File.Exists(temp) ? ZipArchiveMode.Update : ZipArchiveMode.Create))
            {
                foreach (var e in zip.Mode == ZipArchiveMode.Update ? zip.Entries.ToList() : []) e.Delete();
                zip.CreateEntryFromFile(copy, CatalogEntry);
                zip.CreateEntryFromFile(StateFile, StateEntry);
                if (Directory.Exists(catalog.UndoFolder))
                    foreach (var f in Directory.EnumerateFiles(catalog.UndoFolder, "*.bin")) zip.CreateEntryFromFile(f, UndoPrefix + Path.GetFileName(f));
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(copy); File.Delete(temp); }
    }

    /// <summary>Checks an exported file and sets it ready. It takes the place of the current settings the next time the app starts.</summary>
    public void PrepareImport(string file)
    {
        if (Directory.Exists(Staging)) Directory.Delete(Staging, true);
        var work = Staging + ".tmp";
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(Path.Combine(work, "Undo"));
        try
        {
            using (var zip = ZipFile.OpenRead(file))
                foreach (var e in zip.Entries)
                {
                    // Only names this app writes itself, so a strange file cannot put anything elsewhere.
                    bool undo = e.FullName.StartsWith(UndoPrefix, StringComparison.Ordinal) && e.Name.EndsWith(".bin", StringComparison.Ordinal) && e.Name[..^4].All(c => char.IsAsciiDigit(c) || c == '-');
                    if (!undo && e.FullName is not (CatalogEntry or StateEntry)) continue;
                    e.ExtractToFile(undo ? Path.Combine(work, "Undo", e.Name) : Path.Combine(work, e.FullName));
                }
            var (db, state) = (Path.Combine(work, CatalogEntry), Path.Combine(work, StateEntry));
            if (!File.Exists(db) || !File.Exists(state)) throw new InvalidDataException();
            if (JsonSerializer.Deserialize<AppState>(File.ReadAllText(state), Json) is null) throw new InvalidDataException();
            Catalog.CheckImported(db);
            Directory.Move(work, Staging);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or SqliteException) { throw new InvalidOperationException("This is not a settings file exported by this app, or it is damaged. Nothing was changed."); }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }

    /// <summary>Called at startup, before anything is opened. What was there before is kept in the backups.</summary>
    public bool ApplyImport()
    {
        if (!Directory.Exists(Staging)) return false;
        var keep = Path.Combine(BackupFolder, $"before-import-{DateTime.Now:yyyy-MM-dd-HHmmss}");
        Directory.CreateDirectory(keep);
        // Each part is set aside only while its replacement is still waiting, so being cut off here does no harm.
        void Swap(string name, params string[] alsoRemove)
        {
            var (from, to) = (Path.Combine(Staging, name), Path.Combine(folder, name));
            if (!Path.Exists(from)) return;
            foreach (var old in alsoRemove.Prepend(to)) if (Path.Exists(old)) Directory.Move(old, Path.Combine(keep, Path.GetFileName(old)));
            Directory.Move(from, to);
        }
        Swap("Undo");
        Swap(StateEntry);
        Swap(CatalogEntry, CatalogPath + "-wal", CatalogPath + "-shm");
        Directory.Delete(Staging, true);
        return true;
    }
}
