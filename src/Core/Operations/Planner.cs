using System.Globalization;
using System.Text.RegularExpressions;

namespace PhotoConsolidator.Core;

public enum SortKey { Year, Month, Day, TimeBlock, Camera, Lens, Type, Format, Orientation, Resolution, Duration, FrameRate, OriginalFolder, SourceDrive, Rating, Keyword, Country, State, City }

public sealed record SortOptions(IReadOnlyList<SortKey> Levels)
{
    public string MonthFormat { get; init; } = "yyyy-MM";
    public string DayFormat { get; init; } = "yyyy-MM-dd";
    public bool AcceptLowConfidenceDates { get; init; }
}

public enum LetterCase { Keep, Lower, Upper }

public sealed record RenameOptions(string Pattern)
{
    public string Find { get; init; } = "";
    public string ReplaceWith { get; init; } = "";
    public LetterCase Case { get; init; }
    public int StartNumber { get; init; } = 1;
}

/// <summary>Files that belong together: RAW + JPEG, Live Photos, and sidecars.</summary>
public static class Related
{
    /// <summary>Gives each file in one folder a key; files that belong together share it.</summary>
    public static Dictionary<string, string> Keys(IReadOnlyCollection<string> filesInFolder)
    {
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in filesInFolder.Where(f => FileTypes.KindOf(f) is not (MediaKind.Sidecar or MediaKind.Other))
                     .GroupBy(f => Path.Combine(Path.GetDirectoryName(f)!, Path.GetFileNameWithoutExtension(f)), StringComparer.OrdinalIgnoreCase))
        {
            var kinds = g.Select(FileTypes.KindOf).ToHashSet();
            bool heic = g.Any(f => Path.GetExtension(f).ToLowerInvariant() is ".heic" or ".heif");
            foreach (var f in g)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                bool joins = FileTypes.KindOf(f) switch
                {
                    MediaKind.Raw => true,
                    MediaKind.Photo => kinds.Contains(MediaKind.Raw) || kinds.Contains(MediaKind.Video),
                    _ => kinds.Contains(MediaKind.Photo) && (ext == ".mov" || ext == ".mp4" && heic)
                };
                keys[f] = joins ? g.Key : f;
            }
        }
        foreach (var (photo, json) in Takeout.PairJson(filesInFolder).OrderBy(p => Takeout.IsEdited(p.Key)))
            keys.TryAdd(json, keys[photo]);
        foreach (var x in filesInFolder.Where(f => f.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase)))
        {
            var stem = x[..^4];
            if (keys.TryGetValue(stem, out var k)) { keys[x] = k; continue; }
            var owner = filesInFolder.FirstOrDefault(f => FileTypes.KindOf(f) is MediaKind.Raw or MediaKind.Photo or MediaKind.Video && Path.ChangeExtension(f, null).Equals(stem, StringComparison.OrdinalIgnoreCase));
            if (owner is not null) keys[x] = keys[owner];
        }
        foreach (var f in filesInFolder) keys.TryAdd(f, f);
        return keys;
    }
}

/// <summary>Turns a selection, a target and options into a dry run. Never changes a photo file.</summary>
public sealed partial class Planner(Indexer indexer, ITrash trash)
{
    sealed record Picked(FileRecord File, string Relative, string Key);
    sealed record Selection(List<Picked> Files, List<string> Folders, List<string> EmptyFolders, List<string> Notes);

    /// <param name="sidecarsOnly">For deletions: bring sidecars along, but never a RAW or a Live Photo video the user did not pick.</param>
    Selection Expand(IEnumerable<string> paths, bool sidecarsOnly, CancellationToken ct)
    {
        var files = new Dictionary<string, Picked>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>();
        var empty = new List<string>();
        var problems = new List<ScanProblem>();
        var chosen = new List<string>();
        foreach (var raw in paths)
        {
            var p = PathRules.Normalize(raw);
            if (!Directory.Exists(p)) { chosen.Add(p); continue; }
            folders.Add(p);
            var above = Path.GetDirectoryName(p) ?? p;
            var found = Scanner.Files(p, true, problems, ct).ToList();
            foreach (var byFolder in found.GroupBy(f => f.Folder, StringComparer.OrdinalIgnoreCase))
            {
                var keys = Related.Keys(byFolder.Select(f => f.Path).ToList());
                foreach (var f in byFolder) files[f.Path] = new(f, Path.GetRelativePath(above, f.Path), keys[f.Path]);
            }
            var withFiles = found.Select(f => f.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var d in new DirectoryInfo(p).EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Select(d => d.FullName).Append(p))
                if (!withFiles.Contains(d)) empty.Add(Path.GetRelativePath(above, d));
        }
        foreach (var byFolder in chosen.GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(byFolder.Key)) continue;
            var here = Directory.EnumerateFiles(byFolder.Key).Where(f => !f.Contains(PathRules.PartialMarker)).ToList();
            var keys = Related.Keys(here);
            var wanted = byFolder.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var wantedKeys = wanted.Where(f => FileTypes.KindOf(f) != MediaKind.Sidecar && keys.ContainsKey(f)).Select(f => keys[f]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in here)
            {
                bool companion = wantedKeys.Contains(keys[f]) && (!sidecarsOnly || FileTypes.KindOf(f) == MediaKind.Sidecar
                    // the sidecar stays if another photo of the group still needs it
                    && here.Where(o => keys[o] == keys[f] && FileTypes.KindOf(o) != MediaKind.Sidecar).All(wanted.Contains));
                if (!wanted.Contains(f) && !companion) continue;
                if (Scanner.Describe(f) is { } r) files[f] = new(r, Path.GetFileName(f), keys[f]);
            }
        }
        var notes = problems.Count > 0 ? new List<string> { $"{problems.Count} item(s) were not included: " + string.Join("; ", problems.Take(5).Select(p => $"{p.Path} ({p.Message})")) } : [];
        return new(files.Values.OrderBy(f => f.File.Path, StringComparer.OrdinalIgnoreCase).ToList(), folders, empty, notes);
    }

    static void CheckFolders(Selection s, FolderRules rules, string? target, bool removes)
    {
        foreach (var f in s.Folders)
        {
            if (target is not null && PathRules.IsUnder(target, f)) throw new InvalidOperationException($"\"{f}\" cannot be put inside itself.");
            if (!removes) continue;
            var marked = rules.Collections.Concat(rules.Protected).FirstOrDefault(m => PathRules.IsUnder(m, f));
            if (marked is not null) throw new InvalidOperationException($"\"{marked}\" is marked as a Collection or Protected folder. Select the files inside it, or remove the mark first.");
        }
    }

    /// <summary>Copy or Move into the opposite pane's folder.</summary>
    public OperationPlan Transfer(IEnumerable<string> selection, string target, bool move, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        target = PathRules.Normalize(target);
        var sel = Expand(selection, false, ct);
        CheckFolders(sel, rules, target, move);
        var plan = new OperationPlan
        {
            Kind = move ? OperationKind.Move : OperationKind.Copy,
            Title = $"{(move ? "Move" : "Copy")} {sel.Files.Count} file(s) to {target}",
            Verb = move ? "Move" : "Copy", RemovesSource = move, Rules = rules, Trash = trash, Notes = sel.Notes,
            Items = sel.Files.Select(p => new PlanItem { Source = p.File, Wanted = Path.Combine(target, p.Relative), RelatedKey = p.Key }).ToList(),
            FoldersToCreate = sel.EmptyFolders.Select(e => Path.Combine(target, e)).ToList(),
            FoldersToEmpty = move ? sel.Folders : []
        };
        FindMatches(plan, target, progress, ct);
        return plan.Recalculate();
    }

    /// <summary>Looks for the incoming photos in the target folder and its subfolders only, never in the rest of a collection.</summary>
    void FindMatches(OperationPlan plan, string target, IProgress<Progress>? progress, CancellationToken ct)
    {
        var media = plan.Items.Select(i => i.Source).Where(f => f.IsMedia).ToList();
        indexer.LoadInfo(media, progress, ct);
        var broken = media.Where(f => f.Info?.Damage is not null).ToList();
        if (broken.Count > 0) plan.Notes.Add($"{broken.Count} damaged file(s): {string.Join(", ", broken.Take(4).Select(f => $"{f.Name} is {f.Info!.Damage}"))}{(broken.Count > 4 ? " and others" : "")}. Keep another copy if you have one.");
        var where = target;
        if (!Directory.Exists(where)) return;
        progress?.Report(new("Listing existing files", 0, 0));
        var existing = Scanner.Files(where, true, null, ct).ToList();
        // Sidecars are not compared on their own; they go with their photo.
        var incoming = plan.Items.Where(i => !i.IsSidecar && i.Source.IsMedia || i.Source.Kind == MediaKind.Other)
            .Where(i => !string.Equals(i.Wanted, i.Source.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = new Matcher(indexer).Match(incoming.Select(i => i.Source).ToList(), existing, true, progress, ct);
        foreach (var i in incoming) i.Match = matches.GetValueOrDefault(i.Source.Path);
        FindGifts(plan, progress, ct);
        int online = existing.Count(f => f.OnlineOnly && f.IsMedia);
        if (online > 0) plan.Notes.Add($"{online} online-only photo(s) in {where} could not be checked for duplicates.");
    }

    public OperationPlan Delete(IEnumerable<string> selection, FolderRules rules, CancellationToken ct = default)
    {
        var sel = Expand(selection, true, ct);
        CheckFolders(sel, rules, null, true);
        var cut = sel.Files.Where(f => Dvd.IsFile(f.File.Path)).GroupBy(f => f.File.Folder, StringComparer.OrdinalIgnoreCase).Where(g => Directory.Exists(g.Key) && Directory.EnumerateFiles(g.Key).Count(Dvd.IsFile) > g.Count()).ToList();
        if (cut.Count > 0) sel.Notes.Add($"{cut.Sum(g => g.Count())} file(s) are parts of a DVD whose other parts stay. The DVD may no longer play without them.");
        return new OperationPlan
        {
            Kind = OperationKind.Delete, Title = $"Delete {sel.Files.Count} file(s)", Verb = "Delete", Rules = rules, Trash = trash, Notes = sel.Notes,
            Items = sel.Files.Select(p => new PlanItem { Source = p.File, RelatedKey = p.Key }).ToList(),
            FoldersToEmpty = sel.Folders
        }.Recalculate();
    }

    public OperationPlan NewFolder(string parent, string name, FolderRules rules)
    {
        if (string.IsNullOrWhiteSpace(name) || PathRules.SafeName(name) != name) throw new InvalidOperationException("That is not a valid folder name.");
        var path = Path.Combine(PathRules.Normalize(parent), name);
        if (Directory.Exists(path) || File.Exists(path)) throw new InvalidOperationException("Something with that name already exists.");
        if (rules.IsProtected(path)) throw new InvalidOperationException("This folder is Protected, so nothing can be added to it.");
        return new OperationPlan { Kind = OperationKind.NewFolder, Title = $"New folder {path}", Verb = "Create", Rules = rules, Trash = trash, FoldersToCreate = [path] }.Recalculate();
    }

    /// <param name="target">Null to sort in place, inside each file's current top folder.</param>
    public OperationPlan Sort(IEnumerable<string> selection, string? target, SortOptions options, bool move, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        if (options.Levels.Count == 0) throw new InvalidOperationException("Choose at least one thing to sort by.");
        var paths = selection.ToList();
        var sel = Expand(paths, false, ct);
        bool inPlace = target is null;
        move |= inPlace;
        if (!inPlace) CheckFolders(sel, rules, target, move);
        indexer.LoadInfo(sel.Files.Select(f => f.File).ToList(), progress, ct);
        WarnCamcorder(sel);
        var lead = Leads(sel);
        var items = sel.Files.Select(p =>
        {
            var root = target ?? (p.Relative.Contains('\\') ? Path.Combine(p.File.Path[..^p.Relative.Length], p.Relative.Split('\\')[0]) : p.File.Folder);
            var parts = options.Levels.SelectMany(k => FolderNames(lead[p.Key], k, options)).Select(PathRules.SafeName).ToList();
            // One "No location" folder is enough, also when sorting by country, state and city.
            foreach (var none in new[] { "No location", "Away from towns", "No date" })
                while (parts.Count(x => x == none) > 1) parts.RemoveAt(parts.LastIndexOf(none));
            return new PlanItem { Source = p.File, RelatedKey = p.Key, Wanted = Path.Combine([PathRules.Normalize(root), .. parts, p.File.Name]) };
        }).ToList();
        var plan = new OperationPlan
        {
            Kind = OperationKind.Sort, Title = $"Sort {items.Count} file(s) by {string.Join(", then ", options.Levels)}", Verb = move ? "Move" : "Copy",
            RemovesSource = move, Rules = rules, Trash = trash, Notes = sel.Notes, Items = items,
            // In place, the selected folder is where the sorted folders go, so only what is below it can be emptied.
            FoldersToEmpty = !move ? [] : inPlace ? Subfolders(sel.Folders) : sel.Folders
        };
        if (!inPlace) FindMatches(plan, PathRules.Normalize(target!), progress, ct);
        return plan.Recalculate();
    }

    static List<string> Subfolders(IEnumerable<string> folders) => folders.SelectMany(Directory.EnumerateDirectories).Where(d => !Scanner.IsHiddenSystem(new DirectoryInfo(d)) && !Scanner.IsLink(new DirectoryInfo(d))).ToList();

    /// <summary>The photo that speaks for its group, so a RAW and its JPEG never end up in different folders.</summary>
    static Dictionary<string, FileRecord> Leads(Selection sel) => sel.Files.GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.OrderBy(f => f.File.Kind).ThenBy(f => f.File.Info?.LowConfidenceDate ?? true).First().File, StringComparer.OrdinalIgnoreCase);

    static IEnumerable<string> FolderNames(FileRecord f, SortKey key, SortOptions o)
    {
        var i = f.Info;
        DateTime? date = i is { Taken: { } t } && (!i.LowConfidenceDate || o.AcceptLowConfidenceDates) ? t : null;
        string Date(string format, bool knownYear, bool knownMonth)
        {
            if (date is not { } d) return "No date";
            if (i!.ApproximateTo == "year" && !knownYear) return "Unknown month";
            if (i.ApproximateTo == "month" && !knownMonth) return "Unknown day";
            return d.ToString(format, CultureInfo.InvariantCulture);
        }
        yield return key switch
        {
            SortKey.Year => Date("yyyy", true, true),
            SortKey.Month => Date(o.MonthFormat, false, true),
            SortKey.Day => Date(o.DayFormat, false, false),
            SortKey.TimeBlock => date is not { } d ? "No date" : i!.ApproximateTo is not null ? "Unknown time"
                : d.Hour switch { < 5 => "Night", < 12 => "Morning", < 17 => "Afternoon", < 22 => "Evening", _ => "Night" },
            SortKey.Camera => i?.Camera ?? "No camera",
            SortKey.Lens => i?.Lens ?? "No lens",
            SortKey.Type => f.Kind switch { MediaKind.Photo => "Photos", MediaKind.Raw => "RAW", MediaKind.Video => "Videos", _ => "Other" },
            SortKey.Format => Path.GetExtension(f.Path).TrimStart('.').ToUpperInvariant() is { Length: > 0 } e ? (e == "JPEG" ? "JPG" : e) : "No extension",
            SortKey.Orientation => i is not { Width: > 0, Height: > 0 } ? "No size"
                : (i.Orientation >= 5 ? i.Height : i.Width).CompareTo(i.Orientation >= 5 ? i.Width : i.Height) switch { > 0 => "Landscape", < 0 => "Portrait", _ => "Square" },
            SortKey.Resolution => i is not { Width: > 0 } ? "No size" : i.MegaPixels switch { < 2 => "Under 2 MP", < 8 => "2 to 8 MP", < 16 => "8 to 16 MP", _ => "16 MP and over" },
            SortKey.Duration => i?.DurationSeconds switch { null => "No duration", < 30 => "Under 30 seconds", < 300 => "30 seconds to 5 minutes", _ => "Over 5 minutes" },
            SortKey.FrameRate => i?.FrameRate is { } r ? $"{Math.Round(r)} fps" : "No frame rate",
            SortKey.OriginalFolder => Path.GetFileName(f.Folder) is { Length: > 0 } n ? n : "Drive root",
            SortKey.SourceDrive => "Drive " + (Path.GetPathRoot(f.Path) ?? "").Trim('\\', ':'),
            SortKey.Rating => i?.Rating is { } s ? $"{s} star{(s == 1 ? "" : "s")}" : "No rating",
            SortKey.Country or SortKey.State or SortKey.City => i is not { HasGps: true } ? "No location"
                : Places.Near(i.Latitude!.Value, i.Longitude!.Value) is not { } place ? "Away from towns"
                : (key == SortKey.Country ? place.Country : key == SortKey.State ? place.State : place.City) is { Length: > 0 } name ? name : "Unknown",
            SortKey.Keyword => i?.Keywords.FirstOrDefault(k => !k.StartsWith("approximate date", StringComparison.OrdinalIgnoreCase)) ?? "No keywords",
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
    }

    /// <summary>Renames in place. Related files keep a shared name and every file keeps its extension.</summary>
    public OperationPlan Rename(IEnumerable<string> selection, RenameOptions o, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(o.Pattern)) throw new InvalidOperationException("Enter a naming pattern.");
        var sel = Expand(selection, false, ct);
        indexer.LoadInfo(sel.Files.Select(f => f.File).ToList(), progress, ct);
        WarnCamcorder(sel);
        var lead = Leads(sel);
        var order = lead.OrderBy(l => l.Value.Info?.Taken ?? DateTime.MaxValue).ThenBy(l => l.Value.Path, StringComparer.OrdinalIgnoreCase).Select((l, n) => (l.Key, n)).ToDictionary(x => x.Key, x => x.n, StringComparer.OrdinalIgnoreCase);
        int undated = 0;
        var items = sel.Files.Select(p =>
        {
            var l = lead[p.Key];
            var oldStem = Path.GetFileNameWithoutExtension(l.Path);
            var stem = PathRules.SafeName(NewStem(l, oldStem, o, o.StartNumber + order[p.Key], ref undated));
            // Keeps "IMG_1.jpg.xmp" and "IMG_1.jpg.json" attached to the new name.
            var rest = p.File.Name.StartsWith(oldStem, StringComparison.OrdinalIgnoreCase) ? p.File.Name[oldStem.Length..]
                : p.File.Kind == MediaKind.Sidecar ? Path.GetExtension(l.Path) + Path.GetExtension(p.File.Path) : Path.GetExtension(p.File.Path);
            return new PlanItem { Source = p.File, RelatedKey = p.Key, Wanted = Path.Combine(p.File.Folder, stem + rest) };
        }).ToList();
        if (undated > 0) sel.Notes.Add($"{undated} file(s) have no reliable date; \"no date\" is used in the name.");
        return new OperationPlan
        {
            Kind = OperationKind.Rename, Title = $"Rename {items.Count} file(s)", Verb = "Rename", RemovesSource = true, Rules = rules, Trash = trash, Notes = sel.Notes, Items = items
        }.Recalculate();
    }

    static string NewStem(FileRecord f, string old, RenameOptions o, int number, ref int undated)
    {
        var i = f.Info;
        DateTime? date = i is { Taken: { } t, LowConfidenceDate: false } ? t : null;
        bool missing = false;
        var s = TokenPattern().Replace(o.Pattern, m =>
        {
            var (name, format) = (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value);
            string When(string f) { if (date is { } d) return d.ToString(f, CultureInfo.InvariantCulture); missing = true; return "no date"; }
            return name switch
            {
                "name" => old,
                "date" => When(format.Length > 0 ? format : "yyyy-MM-dd"),
                "time" => When(format.Length > 0 ? format : "HHmmss"),
                "camera" => i?.Camera ?? "no camera",
                "city" or "country" => i is { HasGps: true } && Places.Near(i.Latitude!.Value, i.Longitude!.Value) is { } place ? name == "city" ? place.City : place.Country : "no location",
                "folder" => Path.GetFileName(f.Folder),
                "n" => number.ToString(format.Length > 0 && format.All(c => c == '0') ? format : "000", CultureInfo.InvariantCulture),
                _ => throw new InvalidOperationException($"\"{{{m.Groups[1].Value}}}\" is not something that can be used in a name.")
            };
        });
        if (missing) undated++;
        if (o.Find.Length > 0) s = s.Replace(o.Find, o.ReplaceWith, StringComparison.OrdinalIgnoreCase);
        return o.Case switch { LetterCase.Lower => s.ToLowerInvariant(), LetterCase.Upper => s.ToUpperInvariant(), _ => s };
    }

    /// <summary>Camcorder cards only work as a whole, with every file where the camera put it.</summary>
    static void WarnCamcorder(Selection sel)
    {
        int n = sel.Files.Count(f => f.File.Path.Contains(@"\AVCHD\", StringComparison.OrdinalIgnoreCase) || f.File.Path.Contains(@"\BDMV\", StringComparison.OrdinalIgnoreCase));
        int dvd = sel.Files.GroupBy(f => f.File.Folder, StringComparer.OrdinalIgnoreCase).Where(g => Directory.Exists(g.Key) && Directory.EnumerateFiles(g.Key, "*.ifo").Any()).Sum(g => g.Count());
        if (dvd > 0) sel.Notes.Add($"{dvd} file(s) are parts of a DVD. DVD players need all of them together, with exactly these names, to play the whole video.");
        if (n > 0) sel.Notes.Add($"{n} file(s) are in a camcorder folder (AVCHD). Some programs need its folders and file names exactly as they are, to play the videos or to join long recordings.");
    }

    /// <param name="target">Null to bring files up into each selected folder itself.</param>
    public OperationPlan Flatten(IEnumerable<string> selection, string? target, bool move, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var sel = Expand(selection, false, ct);
        if (sel.Folders.Count == 0) throw new InvalidOperationException("Select at least one folder to flatten.");
        bool inPlace = target is null;
        move |= inPlace;
        if (!inPlace) CheckFolders(sel, rules, target, move);
        var notes = sel.Notes;
        WarnCamcorder(sel);
        var plan = new OperationPlan
        {
            Kind = OperationKind.Flatten, Title = $"Flatten {sel.Folders.Count} folder(s)", Verb = move ? "Move" : "Copy", RemovesSource = move, Rules = rules, Trash = trash, Notes = notes,
            Items = sel.Files.Select(p => new PlanItem
            {
                Source = p.File, RelatedKey = p.Key,
                Wanted = Path.Combine(target is null ? sel.Folders.First(d => PathRules.IsUnder(p.File.Path, d)) : PathRules.Normalize(target), p.File.Name)
            }).ToList(),
            FoldersToEmpty = !move ? [] : inPlace ? Subfolders(sel.Folders) : sel.Folders
        };
        if (!inPlace) FindMatches(plan, PathRules.Normalize(target!), progress, ct);
        return plan.Recalculate();
    }

    // Editing tags is in EditPlanner.cs.

    [GeneratedRegex(@"\{([A-Za-z]+)(?::([^}]*))?\}")]
    private static partial Regex TokenPattern();
}
