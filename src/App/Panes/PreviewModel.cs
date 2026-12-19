using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>Answers "how should this file look in the dry run?" for the panes. Built from the plan, never from separate logic.</summary>
public sealed class PreviewModel
{
    readonly Dictionary<string, (Mark, string?, string?)> _marks = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<(string Path, FileRecord? Source, string Text)>> _ghosts = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _newFolders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> _arriving = new(StringComparer.OrdinalIgnoreCase);

    public PreviewModel(OperationPlan plan)
    {
        foreach (var s in plan.Steps)
        {
            if (s.Kind == StepKind.CreateFolder) _newFolders.Add(s.Source);
            else if (s.Kind == StepKind.RemoveFolder) _marks[s.Source] = (Mark.Leaving, "Removed if empty", null);
        }
        if (plan.FixedSteps is not null) FromSteps(plan); else FromItems(plan);
    }

    void FromSteps(OperationPlan plan)
    {
        foreach (var s in plan.Steps)
            switch (s.Kind)
            {
                case StepKind.Delete: _marks[s.Source] = (Mark.Deleted, "Will be deleted", null); break;
                case StepKind.Unedit: _marks[s.Source] = (Mark.Changed, "Previous tags put back", null); break;
                case StepKind.Move: Place(s.Source, s.Dest!, Scanner.Describe(s.Source), true); break;
                case StepKind.Restore: Ghost(s.Dest!, Scanner.Describe(s.Source), "Restored"); break;
            }
    }

    void FromItems(OperationPlan plan)
    {
        foreach (var i in plan.Items)
        {
            var p = i.Source.Path;
            if (i.GivesTags)
            {
                var to = i.Match!.Existing.Path;
                _changes[to] = i.Gift!.Changes.ToDictionary(c => c.Field);
                _marks[to] = (Mark.Changed, "\u270E Gets " + string.Join(", ", i.Gift.Changes.Select(c => Row.Label(c.Field))), null);
            }
            switch (i.Outcome)
            {
                case Outcome.Undecided: _marks[p] = (Mark.Undecided, i.HasNameConflict ? "Same name: choose" : "⚠ " + LevelText(i.Match!.Level) + ": choose", null); break;
                case Outcome.LeftBehind: _marks[p] = (Mark.Skipped, "Left behind: " + i.Reason, null); break;
                case Outcome.Blocked: _marks[p] = (Mark.Skipped, "⛔ " + i.Reason, null); break;
                case Outcome.NoChange: _marks[p] = (Mark.Skipped, i.Reason, null); break;
                case Outcome.Proceed when plan.Kind == OperationKind.Delete: _marks[p] = (Mark.Deleted, "🗑 Will be deleted", null); break;
                case Outcome.Proceed when i.Edit is { } e:
                    _changes[p] = e.Changes.ToDictionary(c => c.Field);
                    if (e.Step == StepKind.Upgrade) { _changes.Remove(p); _marks[p] = (Mark.Copied, "New copy as " + Path.GetExtension(e.Target)[1..].ToUpperInvariant(), null); Ghost(e.Target, i.Source, "New, upgraded"); _changes[e.Target] = e.Changes.Where(c => c.Old is not null || c.New is not null).ToDictionary(c => c.Field); }
                    else _marks[p] = (Mark.Changed, "\u270E " + string.Join(", ", e.Changes.Select(c => Row.Label(c.Field) + (c.Old is null ? "" : ", was " + Row.Show(c.Field, c.Old))).Concat(e.Raw.Select(r => r.Tag + (r.Old is null ? "" : ", was " + r.Old)))), null);
                    break;
                case Outcome.Proceed:
                    if (i.Overwrites) _marks[i.Final!] = (Mark.Replaced, "⚠ Will be replaced", null);
                    Place(p, i.Final!, i.Source, plan.RemovesSource, i.Overwrites, i.HasNameConflict);
                    break;
            }
        }
    }

    void Place(string from, string to, FileRecord? source, bool leaves, bool overwrites = false, bool renamedForConflict = false)
    {
        bool sameFolder = string.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase);
        if (leaves && sameFolder) { _marks[from] = (Mark.Renamed, Path.GetFileName(from), Path.GetFileName(to)); return; }
        _marks[from] = leaves ? (Mark.Leaving, "→ " + Row.Shorten(Path.GetDirectoryName(to)!, 18), null) : (Mark.Copied, "Copied → " + Row.Shorten(Path.GetDirectoryName(to)!, 18), null);
        if (!overwrites) Ghost(to, source, renamedForConflict ? "New; number added" : "New");
    }

    void Ghost(string path, FileRecord? source, string text)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (!_ghosts.TryGetValue(folder, out var list)) _ghosts[folder] = list = [];
        list.Add((path, source, text));
        for (var d = folder; d is not null; d = Path.GetDirectoryName(d)) _arriving[d] = _arriving.GetValueOrDefault(d) + 1;
    }

    readonly Dictionary<string, Dictionary<TagField, FieldChange>> _changes = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<TagField, FieldChange>? ChangesFor(string path) => _changes.GetValueOrDefault(path);

    public (Mark, string?, string?) For(string path, bool isFolder)
    {
        if (_marks.TryGetValue(path, out var m)) return m;
        if (isFolder && _arriving.TryGetValue(path, out var n)) return (Mark.Copied, $"{n} file(s) arriving", null);
        return (Mark.None, null, null);
    }

    public IEnumerable<(string Path, bool IsFolder, string Text, FileRecord? Source)> GhostsIn(string folder)
    {
        foreach (var f in _newFolders)
            if (string.Equals(Path.GetDirectoryName(f), folder, StringComparison.OrdinalIgnoreCase))
                yield return (f, true, $"New folder, {_arriving.GetValueOrDefault(f)} file(s)", null);
        if (_ghosts.TryGetValue(folder, out var list))
            foreach (var (p, s, t) in list)
                // The ghost keeps the details of the file it stands for, but shows its future path.
                yield return (p, false, t, s is null ? null : new FileRecord { Path = p, Size = s.Size, ModifiedUtc = s.ModifiedUtc, CreatedUtc = s.CreatedUtc, Kind = s.Kind, OnlineOnly = s.OnlineOnly, Info = s.Info });
    }

    public static string LevelText(MatchLevel l) => l switch
    {
        MatchLevel.Exact => "Exact duplicate", MatchLevel.SameDifferentTags => "Same photo, different tags",
        MatchLevel.CompressedCopy => "Compressed copy", MatchLevel.Possible => "Possible match", _ => ""
    };

    public static string GroupText(MatchGroup g) => g switch
    {
        MatchGroup.Exact => "exact duplicates of photos already there", MatchGroup.DifferentTags => "same photo as one already there, with different tags",
        MatchGroup.CompressedCopy => "compressed or equal copies of photos already there", MatchGroup.BetterCopy => "better-quality copies of photos already there",
        _ => "possible matches that could not be confirmed"
    };
}
