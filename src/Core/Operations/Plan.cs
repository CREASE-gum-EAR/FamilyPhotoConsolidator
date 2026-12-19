namespace PhotoConsolidator.Core;

public enum StepKind { CreateFolder, Copy, Move, Delete, RemoveFolder, Restore, Edit, NewSidecar, Upgrade, Unedit }
public enum StepStatus { Pending, Running, Done, Skipped, Failed }

/// <summary>One change on disk. Steps are drawn in the preview, run by the executor and stored for undo.</summary>
public sealed class Step
{
    public int Seq { get; set; }
    public StepKind Kind { get; init; }
    public string Source { get; init; } = "";
    public string? Dest { get; init; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; } = DateTime.UnixEpoch;
    public bool Overwrite { get; init; }
    public StepStatus Status { get; set; }
    public string? Detail { get; set; }
    public string? TrashPath { get; set; }
    /// <summary>Room the new file needs, where that is not the size of the source.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public long Writes { get; init; }

    /// <summary>Instructions for tag edits, as JSON. For Unedit, the file that holds the undo information.</summary>
    public string? Payload { get; init; }
}

/// <summary>Merge is no longer offered; it stays so that older entries in the log can still be read and undone.</summary>
public enum OperationKind { Copy, Move, Merge, Sort, Rename, Flatten, Delete, NewFolder, Undo, Edit }

/// <summary>Kinds of match the user is asked about separately.</summary>
public enum MatchGroup { Exact, DifferentTags, CompressedCopy, BetterCopy, Possible }

public enum GroupChoice { Unset, Proceed, LeaveBehind, Custom }
/// <summary>AddTags leaves the photo behind, but gives the existing copy the tags it lacks.</summary>
public enum ItemChoice { Unset, Proceed, LeaveBehind, Replace, AddTags }
public enum NameChoice { KeepBoth, LeaveBehind, Overwrite, Custom }
public enum Outcome { Undecided, Proceed, LeftBehind, Blocked, NoChange }

public sealed class PlanItem
{
    public required FileRecord Source { get; init; }
    /// <summary>Where the file would go if nothing were in the way. Null for deletions.</summary>
    public string? Wanted { get; init; }
    /// <summary>Files with the same key are renamed together.</summary>
    public required string RelatedKey { get; init; }
    public bool IsSidecar => Source.Kind == MediaKind.Sidecar;

    public FileEdit? Edit { get; init; }
    public MatchResult? Match { get; set; }
    /// <summary>The edit that would give the existing copy what this photo knows and it does not. Null when it lacks nothing.</summary>
    public FileEdit? Gift { get; set; }
    public ItemChoice Choice { get; set; }
    public ItemChoice NameItemChoice { get; set; }
    public bool Excluded { get; set; }

    // Results of the latest calculation.
    public string? Final { get; internal set; }
    public bool HasNameConflict { get; internal set; }
    public bool Overwrites { get; internal set; }
    public bool GivesTags { get; internal set; }
    public Outcome Outcome { get; internal set; }
    public string? Reason { get; internal set; }

    public MatchGroup? Group => Match is null ? null : Match.Level switch
    {
        MatchLevel.Exact => MatchGroup.Exact,
        MatchLevel.SameDifferentTags => MatchGroup.DifferentTags,
        MatchLevel.CompressedCopy => Match.Quality == MatchQuality.SourceIsBetter ? MatchGroup.BetterCopy : MatchGroup.CompressedCopy,
        _ => MatchGroup.Possible
    };
}

public sealed record CollectionChange(string Collection, string Action, int Files);

/// <summary>
/// A dry run. Holds everything the operation would do and recalculates when the user changes a choice.
/// Nothing here writes to disk.
/// </summary>
public sealed class OperationPlan
{
    public required OperationKind Kind { get; init; }
    public required string Title { get; init; }
    /// <summary>Verb for the confirm button, such as "Move".</summary>
    public required string Verb { get; init; }
    /// <summary>The originals leave their place (move, sort in place, rename) instead of being copied.</summary>
    public bool RemovesSource { get; init; }
    public required FolderRules Rules { get; init; }
    public List<PlanItem> Items { get; init; } = [];
    public List<string> FoldersToCreate { get; init; } = [];
    /// <summary>Folders the user selected as a whole; removed at the end of a move if nothing is left in them.</summary>
    public List<string> FoldersToEmpty { get; init; } = [];
    /// <summary>Ready-made steps, used by undo.</summary>
    public List<Step>? FixedSteps { get; init; }
    public long? UndoesOperation { get; init; }
    public List<string> Notes { get; init; } = [];
    public ITrash Trash { get; init; } = new Trash();

    public Dictionary<MatchGroup, GroupChoice> Choices { get; } = [];
    public NameChoice NameChoice { get; set; } = NameChoice.KeepBoth;
    /// <summary>The second warning. Covers this operation only.</summary>
    public bool CollectionWarningWaived { get; set; }

    public IReadOnlyList<Step> Steps { get; private set; } = [];
    public IReadOnlyList<CollectionChange> CollectionChanges { get; private set; } = [];
    public IReadOnlyList<string> Warnings { get; private set; } = [];
    public string? Blocker { get; private set; }
    public bool CanConfirm => Blocker is null;
    public long BytesToWrite { get; private set; }
    public long? FreeBytes { get; private set; }

    public int Count(Outcome o) => Items.Count(i => i.Outcome == o);
    public int FilesChanged => FixedSteps is not null ? Steps.Count(s => s.Kind is not (StepKind.CreateFolder or StepKind.RemoveFolder)) : Count(Outcome.Proceed);
    /// <summary>Existing copies that get missing tags as part of this operation.</summary>
    public int CopiesTagged => Items.Count(i => i.GivesTags);
    public IEnumerable<IGrouping<MatchGroup, PlanItem>> Matches => Items.Where(i => i.Group is not null && !i.Excluded).GroupBy(i => i.Group!.Value).OrderBy(g => g.Key);

    /// <summary>For tests and unusual file systems.</summary>
    internal Func<string, bool> Exists { get; init; } = p => File.Exists(p) || Directory.Exists(p);

    public OperationPlan Recalculate()
    {
        if (FixedSteps is not null) CalculateFixed();
        else Calculate();
        for (int i = 0; i < Steps.Count; i++) Steps[i].Seq = i;
        Check();
        return this;
    }

    void CalculateFixed()
    {
        Steps = FixedSteps!;
        CollectionChanges = Steps.SelectMany(s => Touches(s).Select(t => (t.Path, t.Action)))
            .Select(t => (Collection: Rules.CollectionOf(t.Path), t.Action)).Where(t => t.Collection is not null)
            .GroupBy(t => (t.Collection, t.Action)).Select(g => new CollectionChange(g.Key.Collection!, g.Key.Action, g.Count())).ToList();

        static IEnumerable<(string Path, string Action)> Touches(Step s) => s.Kind switch
        {
            StepKind.Delete => [(s.Source, "delete")],
            StepKind.Move => [(s.Source, "move")],
            StepKind.Unedit => [(s.Source, "edit")],
            _ => []
        };
    }

    void Calculate()
    {
        foreach (var i in Items) DecideContent(i);
        // The tags were worked out from the copy as it is now, so it can be given tags once, and not if it is replaced.
        var taken = Items.Where(i => i.Outcome == Outcome.Proceed && Replaces(i)).Select(i => i.Match!.Existing.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var i in Items.Where(i => i.GivesTags && !taken.Add(i.Match!.Existing.Path)).ToList())
            (i.GivesTags, i.Outcome, i.Reason) = (false, Outcome.Blocked, "Another photo already changes the same copy");
        // Sidecars go wherever their photo goes.
        foreach (var g in Items.GroupBy(i => i.RelatedKey, StringComparer.OrdinalIgnoreCase))
        {
            var media = g.Where(i => !i.IsSidecar).ToList();
            if (media.Count == 0) continue;
            var lead = media.FirstOrDefault(i => i.Outcome == Outcome.Proceed) ?? media.FirstOrDefault(i => i.Outcome == Outcome.Undecided) ?? media[0];
            foreach (var s in g.Where(i => i.IsSidecar && !i.Excluded && i.Outcome != Outcome.Blocked))
                (s.Outcome, s.Reason) = (lead.Outcome, lead.Outcome == Outcome.Proceed ? null : "Stays with its photo");
        }

        // Moving one file can free the name another one needs, so repeat until the names settle.
        var settled = Items.Select(i => i.Outcome).ToList();
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < Items.Count; i++) if (Items[i].Outcome is not Outcome.Undecided) Items[i].Outcome = settled[i];
            var before = Items.Select(i => i.Outcome).ToList();
            AssignNames(round == 0 ? null : _leaving);
            var leaving = Leaving();
            bool same = _leaving is not null && leaving.SetEquals(_leaving);
            _leaving = leaving;
            if (same) break;
        }
        _leaving = null;
        BuildSteps();
    }

    HashSet<string>? _leaving;

    HashSet<string> Leaving() => Items.Where(i => i.Outcome == Outcome.Proceed && RemovesSource)
        .Select(i => i.Source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

    void DecideContent(PlanItem i)
    {
        i.Final = null; i.HasNameConflict = false; i.Overwrites = false; i.Reason = null; i.GivesTags = false;
        (i.Outcome, i.Reason) = Decide();

        (Outcome, string?) Decide()
        {
            if (i.Excluded) return (Outcome.LeftBehind, "Excluded");
            if (Edit(i) is { } e)
            {
                if (e.Blocked is not null) return (Outcome.Blocked, e.Blocked);
                if (e.Payload is null) return (Outcome.NoChange, e.WhyNot ?? "Nothing to change");
                if (Rules.IsProtected(i.Source.Path)) return (Outcome.Blocked, "In a Protected folder");
                if (Rules.IsProtected(e.Target)) return (Outcome.Blocked, "The target is in a Protected folder");
                return (Outcome.Proceed, null);
            }
            bool changesSource = RemovesSource || Kind == OperationKind.Delete;
            if (changesSource && Rules.IsProtected(i.Source.Path)) return (Outcome.Blocked, "In a Protected folder");
            if (i.Wanted is not null && Rules.IsProtected(i.Wanted)) return (Outcome.Blocked, "The target is in a Protected folder");
            if (i.Wanted is not null && string.Equals(i.Wanted, i.Source.Path, StringComparison.Ordinal)) return (Outcome.NoChange, "Already there");
            if (i.Group is { } g)
            {
                var choice = Choices.GetValueOrDefault(g);
                if (choice == GroupChoice.LeaveBehind) return (Outcome.LeftBehind, MatchText(i));
                if (choice == GroupChoice.Unset) return (Outcome.Undecided, MatchText(i));
                if (choice == GroupChoice.Custom)
                    switch (i.Choice)
                    {
                        case ItemChoice.Unset: return (Outcome.Undecided, MatchText(i));
                        case ItemChoice.LeaveBehind: return (Outcome.LeftBehind, MatchText(i));
                        case ItemChoice.AddTags when i.Gift?.Payload is null: return (Outcome.Blocked, i.Gift?.Blocked ?? "The existing copy lacks nothing");
                        case ItemChoice.AddTags when Rules.IsProtected(i.Match!.Existing.Path): return (Outcome.Blocked, "The existing copy is in a Protected folder");
                        case ItemChoice.AddTags: i.GivesTags = true; return (Outcome.LeftBehind, "Its tags go to " + i.Match!.Existing.Path);
                        case ItemChoice.Replace when Rules.IsProtected(i.Match!.Existing.Path): return (Outcome.Blocked, "The copy to replace is in a Protected folder");
                    }
            }
            return (Outcome.Proceed, null);
        }
    }

    static FileEdit? Edit(PlanItem i) => i.Edit;

    static string MatchText(PlanItem i) => $"{i.Match!.Evidence}: {i.Match.Existing.Path}";

    bool Replaces(PlanItem i) => i.Group is { } g && Choices.GetValueOrDefault(g) == GroupChoice.Custom && i.Choice == ItemChoice.Replace;

    /// <summary>A replacement takes over the existing copy's folder and name, but keeps its own file type.</summary>
    static string ReplacementPath(PlanItem i) => Path.ChangeExtension(i.Match!.Existing.Path, Path.GetExtension(i.Source.Path));

    void AssignNames(HashSet<string>? leaving)
    {
        leaving ??= Leaving();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Taken(string p) => used.Contains(p) || (Exists(p) && !leaving.Contains(p));

        foreach (var group in Items.Where(i => i.Outcome == Outcome.Proceed && i.Wanted is not null).GroupBy(i => i.RelatedKey + "|" + Path.GetDirectoryName(i.Wanted), StringComparer.OrdinalIgnoreCase))
        {
            var members = group.ToList();
            foreach (var i in members) { i.HasNameConflict = false; i.Overwrites = false; }
            foreach (var i in members.Where(Replaces))
            {
                i.Final = ReplacementPath(i);
                i.Overwrites = PathRules.Same(i.Final, i.Match!.Existing.Path);
                if (!i.Overwrites && Taken(i.Final)) { (i.Outcome, i.Reason) = (Outcome.Blocked, "Another file already has the name it would take"); continue; }
                if (!used.Add(i.Final)) (i.Outcome, i.Reason) = (Outcome.Blocked, "Two photos would replace the same copy");
            }
            members.RemoveAll(Replaces);
            // Renaming only the letter case is not a conflict with itself.
            var clash = members.Where(i => Taken(i.Wanted!) && !PathRules.Same(i.Wanted!, i.Source.Path)).ToList();
            if (clash.Count > 0)
            {
                foreach (var i in clash) i.HasNameConflict = true;
                var act = NameChoice == NameChoice.Custom
                    ? clash.Select(i => i.NameItemChoice).FirstOrDefault(c => c != ItemChoice.Unset) switch
                    {
                        ItemChoice.Proceed => NameChoice.KeepBoth, ItemChoice.LeaveBehind => NameChoice.LeaveBehind,
                        ItemChoice.Replace => NameChoice.Overwrite, _ => NameChoice.Custom
                    }
                    : NameChoice;
                if (act == NameChoice.Custom) { foreach (var i in members) (i.Outcome, i.Reason) = (Outcome.Undecided, "Another file has this name"); continue; }
                if (act == NameChoice.LeaveBehind) { foreach (var i in members) (i.Outcome, i.Reason) = (Outcome.LeftBehind, "Another file has this name"); continue; }
                if (act == NameChoice.Overwrite && clash.All(i => !used.Contains(i.Wanted!) && File.Exists(i.Wanted!)))
                {
                    foreach (var i in members) { i.Final = i.Wanted; i.Overwrites = clash.Contains(i); used.Add(i.Final!); }
                    continue;
                }
                var stem = SharedStem(members);
                int n = 2;
                while (members.Any(i => Taken(WithSuffix(i.Wanted!, stem, n)))) n++;
                foreach (var i in members) { i.Final = WithSuffix(i.Wanted!, stem, n); used.Add(i.Final); }
                continue;
            }
            foreach (var i in members)
            {
                i.Final = i.Wanted;
                if (!used.Add(i.Final!)) { (i.Outcome, i.Reason) = (Outcome.Blocked, "Two files would get the same name"); }
            }
        }
    }

    static string SharedStem(List<PlanItem> members)
    {
        var lead = members.FirstOrDefault(i => !i.IsSidecar) ?? members[0];
        return Path.GetFileNameWithoutExtension(lead.Wanted!);
    }

    static string WithSuffix(string path, string stem, int n)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        return Path.Combine(dir, name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            ? $"{name[..stem.Length]}_{n}{name[stem.Length..]}"
            : $"{Path.GetFileNameWithoutExtension(name)}_{n}{Path.GetExtension(name)}");
    }

    void BuildSteps()
    {
        var steps = new List<Step>();
        var changes = new Dictionary<(string, string), int>();
        void Touch(string path, string action)
        {
            if (Rules.CollectionOf(path) is { } c) changes[(c, action)] = changes.GetValueOrDefault((c, action)) + 1;
        }

        var go = Items.Where(i => i.Outcome == Outcome.Proceed).ToList();
        var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        void Need(string? folder)
        {
            while (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder) && folders.Add(folder)) folder = Path.GetDirectoryName(folder);
        }
        foreach (var f in FoldersToCreate) Need(f);
        if (Kind is not (OperationKind.Delete or OperationKind.Edit)) foreach (var i in go) Need(Path.GetDirectoryName(i.Final!));
        steps.AddRange(folders.OrderBy(f => f.Length).Select(f => new Step { Kind = StepKind.CreateFolder, Source = f }));

        if (Kind == OperationKind.Edit)
        {
            foreach (var i in go)
            {
                var e = i.Edit!;
                steps.Add(EditStep(e, i.Source));
                i.Final = e.Step == StepKind.Upgrade ? e.Target : null;
                if (e.Step != StepKind.Upgrade) Touch(i.Source.Path, "edit");
            }
        }
        else if (Kind == OperationKind.Delete)
        {
            foreach (var i in go) { steps.Add(FileStep(StepKind.Delete, i)); Touch(i.Source.Path, "delete"); }
        }
        else
        {
            var kind = RemovesSource ? StepKind.Move : StepKind.Copy;
            // When names are swapped or shifted within the batch, go through temporary names.
            var sources = go.Where(_ => RemovesSource).Select(i => i.Source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var staged = go.Where(i => RemovesSource && sources.Contains(i.Final!) && !PathRules.Same(i.Final!, i.Source.Path)).ToList();
            var inTheWay = staged.Select(i => i.Final!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var detour = go.Where(i => inTheWay.Contains(i.Source.Path)).ToDictionary(i => i, i => Path.Combine(i.Source.Folder, $"{i.Source.Name}{PathRules.PartialMarker}-name"));
            foreach (var (i, temp) in detour) steps.Add(FileStep(StepKind.Move, i, temp));
            foreach (var i in go)
            {
                if (i.Overwrites) Touch(i.Final!, "replace");
                if (RemovesSource) Touch(i.Source.Path, PathRules.Same(Path.GetDirectoryName(i.Final!)!, i.Source.Folder) ? "rename" : "move");
                steps.Add(detour.TryGetValue(i, out var temp)
                    ? new Step { Kind = StepKind.Move, Source = temp, Dest = i.Final, Size = i.Source.Size, ModifiedUtc = i.Source.ModifiedUtc, Overwrite = i.Overwrites }
                    : FileStep(kind, i, i.Final, i.Overwrites));
                if (Replaces(i) && !i.Overwrites)
                {
                    var old = i.Match!.Existing;
                    steps.Add(new Step { Kind = StepKind.Delete, Source = old.Path, Size = old.Size, ModifiedUtc = old.ModifiedUtc });
                    Touch(old.Path, "replace");
                }
            }
        }
        foreach (var i in Items.Where(i => i.GivesTags)) { steps.Add(EditStep(i.Gift!, i.Match!.Existing)); Touch(i.Match.Existing.Path, "add tags to"); }
        if (RemovesSource || Kind == OperationKind.Delete)
            foreach (var root in FoldersToEmpty)
            {
                if (Rules.IsProtected(root) || !Directory.Exists(root)) continue;
                var all = new DirectoryInfo(root).EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Select(d => d.FullName).Append(root);
                steps.AddRange(all.Where(d => !Rules.IsProtected(d) && !Rules.IsMarkedFolder(d)).OrderByDescending(d => d.Length).Select(d => new Step { Kind = StepKind.RemoveFolder, Source = d }));
            }
        Steps = steps;
        CollectionChanges = changes.Select(c => new CollectionChange(c.Key.Item1, c.Key.Item2, c.Value)).ToList();

        static Step EditStep(FileEdit e, FileRecord of)
        {
            var file = e.TargetAsPreviewed ?? of; // a sidecar that is edited is its own file
            return new() { Kind = e.Step, Source = file.Path, Dest = e.Step == StepKind.Edit ? null : e.Target, Size = file.Size, ModifiedUtc = file.ModifiedUtc, Writes = e.Payload is { Film: > 0 } i ? Dvd.Size(of.Path, i.Film) : e.Payload?.Parts?.Sum(x => x.Size) ?? file.Size, Payload = System.Text.Json.JsonSerializer.Serialize(e.Payload) };
        }
        static Step FileStep(StepKind k, PlanItem i, string? dest = null, bool overwrite = false) =>
            new() { Kind = k, Source = i.Source.Path, Dest = dest, Size = i.Source.Size, ModifiedUtc = i.Source.ModifiedUtc, Overwrite = overwrite };
    }

    void Check()
    {
        var warnings = new List<string>(Notes);
        Blocker = null;
        BytesToWrite = 0;
        FreeBytes = null;

        var writes = Steps.Where(s => s.Dest is not null && (s.Kind == StepKind.Copy || s.Kind == StepKind.Move && !PathRules.SameVolume(s.Source, s.Dest))).ToList();
        foreach (var byRoot in writes.GroupBy(s => Path.GetPathRoot(s.Dest!)!, StringComparer.OrdinalIgnoreCase))
        {
            long need = byRoot.Sum(s => s.Size);
            BytesToWrite += need;
            if (GetFree(byRoot.Key, out var free, out var format))
            {
                FreeBytes = free;
                if (need + 50_000_000 > free) Blocker = $"Not enough space on {byRoot.Key}: {need / 1e9:F1} GB needed, {free / 1e9:F1} GB free.";
                if (format.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && byRoot.Any(s => s.Size >= 4L << 30))
                    Blocker = $"{byRoot.Key} uses FAT32, which cannot store files of 4 GB or more.";
            }
        }

        // Edits need room for one temporary copy at a time; upgraded videos stay.
        foreach (var byRoot in Steps.Where(s => s.Kind is StepKind.Edit or StepKind.Unedit or StepKind.Upgrade).GroupBy(s => Path.GetPathRoot(s.Source)!, StringComparer.OrdinalIgnoreCase))
        {
            long need = byRoot.Where(s => s.Kind == StepKind.Upgrade).Sum(s => s.Writes) + byRoot.Max(s => Math.Max(s.Writes, s.Kind == StepKind.Upgrade ? 0 : s.Size));
            BytesToWrite += byRoot.Where(s => s.Kind == StepKind.Upgrade).Sum(s => s.Writes);
            if (!GetFree(byRoot.Key, out var free, out var format)) continue;
            FreeBytes = free;
            if (format.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && byRoot.Any(s => s.Writes >= 4L << 30)) Blocker = $"{byRoot.Key} uses FAT32, which cannot store files of 4 GB or more.";
            if (need + 50_000_000 > free) Blocker = $"Not enough space on {byRoot.Key}: {need / 1e9:F1} GB needed, {free / 1e9:F1} GB free.";
        }

        int blocked = Count(Outcome.Blocked);
        if (blocked > 0) warnings.Add($"{blocked} file(s) cannot be included: {string.Join("; ", Items.Where(i => i.Outcome == Outcome.Blocked).GroupBy(i => i.Reason).Select(g => $"{g.Key} ({g.Count()})"))}.");
        int online = Items.Count(i => i.Outcome == Outcome.Proceed && i.Source.OnlineOnly);
        if (online > 0 && Kind is not (OperationKind.Delete or OperationKind.Rename))
            warnings.Add($"{online} online-only file(s), {Items.Where(i => i.Outcome == Outcome.Proceed && i.Source.OnlineOnly).Sum(i => i.Source.Size) / 1e6:F0} MB, will be downloaded first. They could not be checked for duplicates.");
        var deletes = Steps.Where(s => s.Kind == StepKind.Delete).Concat(Steps.Where(s => s.Overwrite)).ToList();
        if (deletes.Count > 0)
            warnings.Add("Removed files go to: " + string.Join(", ", deletes.GroupBy(s => Trash.Destination(s.Kind == StepKind.Delete ? s.Source : s.Dest!, s.Size)).Select(g => $"{g.Key} ({g.Count()})")) + ".");
        if (Steps.Any(s => s.Kind is StepKind.Delete or StepKind.Move or StepKind.Edit && IsCloudFolder(s.Source)))
            warnings.Add("Some of these files are in OneDrive. Changes also affect the cloud copy and your other devices.");
        Warnings = warnings;

        int undecided = Count(Outcome.Undecided);
        Blocker ??= undecided > 0 ? $"Choose what to do with {undecided} file(s) first."
            : Steps.Count == 0 ? "Nothing to do."
            : CollectionChanges.Count > 0 && !CollectionWarningWaived ? "This changes files already in a collection. Accept the second warning to continue."
            : null;
    }

    static bool IsCloudFolder(string path)
    {
        foreach (var v in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } root && PathRules.IsUnder(path, root)) return true;
        return false;
    }

    static bool GetFree(string root, out long free, out string format)
    {
        (free, format) = (0, "");
        try
        {
            if (!root.StartsWith(@"\\", StringComparison.Ordinal)) { var d = new DriveInfo(root); free = d.AvailableFreeSpace; format = d.DriveFormat; return true; }
            return GetDiskFreeSpaceEx(root.TrimEnd('\\') + "\\", out free, out _, out _);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool GetDiskFreeSpaceEx(string dir, out long available, out long total, out long totalFree);

    /// <summary>The only way to obtain permission to run. Fails unless every question has been answered.</summary>
    public Confirmation Confirm()
    {
        Recalculate();
        if (!CanConfirm) throw new InvalidOperationException(Blocker);
        return new Confirmation(this);
    }
}

public sealed class Confirmation
{
    internal Confirmation(OperationPlan plan) => Plan = plan;
    internal OperationPlan Plan { get; }
    internal bool Used { get; set; }
}
