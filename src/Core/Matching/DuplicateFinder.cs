namespace PhotoConsolidator.Core;

/// <summary>Photos that match one another. Level is the weakest link in the group.</summary>
/// <param name="Edited">Holds edited versions, so none is marked as the best: a larger one may just have been enlarged.</param>
public sealed record DuplicateGroup(MatchLevel Level, IReadOnlyList<FileRecord> Files, string Evidence, bool Edited = false)
{
    /// <summary>Best first: undamaged, then RAW, then resolution, then completeness of metadata, then size.</summary>
    public FileRecord SuggestedBest => Files.OrderBy(f => f.Info?.Damage is not null).ThenByDescending(f => f.Kind == MediaKind.Raw)
        .ThenByDescending(f => Math.Round(f.Info?.MegaPixels ?? 0, 1))
        .ThenByDescending(f => (f.Info?.HasGps == true ? 1 : 0) + (f.Info is { Taken: not null, LowConfidenceDate: false } ? 1 : 0) + (f.Info?.Keywords.Length > 0 ? 1 : 0))
        .ThenByDescending(f => f.Size).First();
}

/// <summary>How far a duplicate check goes. Each level includes the ones before it.</summary>
public enum CheckDepth { Identical, SamePicture, Visual }

/// <summary>The order the groups found are listed in.</summary>
public enum DuplicateOrder { BigToSmall, SmallToBig, FolderPath, FileName, OldToNew, NewToOld }

public sealed class DuplicateFinder(Indexer indexer)
{
    public List<DuplicateGroup> Find(IReadOnlyList<FileRecord> files, bool visual, IProgress<Progress>? progress = null, CancellationToken ct = default) =>
        Find(files, visual ? CheckDepth.Visual : CheckDepth.SamePicture, progress, ct);

    /// <summary>Puts the groups in the order chosen. Files without a date taken come last either way.</summary>
    public static List<DuplicateGroup> Order(IEnumerable<DuplicateGroup> groups, DuplicateOrder order)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        static DateTime? Taken(DuplicateGroup g) => g.Files.Select(f => f.Info?.Taken).Where(t => t is not null).Min();
        static string FirstPath(DuplicateGroup g) => g.Files[0].Path;
        return (order switch
        {
            DuplicateOrder.BigToSmall => groups.OrderByDescending(g => g.Files.Max(f => f.Size)),
            DuplicateOrder.SmallToBig => groups.OrderBy(g => g.Files.Max(f => f.Size)),
            DuplicateOrder.FileName => groups.OrderBy(g => g.Files.Select(f => f.Name).Min(cmp), cmp),
            DuplicateOrder.OldToNew => groups.OrderBy(g => Taken(g) is null).ThenBy(Taken),
            DuplicateOrder.NewToOld => groups.OrderBy(g => Taken(g) is null).ThenByDescending(Taken),
            _ => groups.OrderBy(FirstPath, cmp)
        }).ThenBy(FirstPath, cmp).ToList();
    }

    /// <summary>Finds all groups of matching photos within one set of files.</summary>
    public List<DuplicateGroup> Find(IReadOnlyList<FileRecord> files, CheckDepth depth, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var usable = files.Where(f => f.Size > 0 && !f.OnlineOnly && f.IsMedia).ToList();
        var parent = usable.ToDictionary(f => f, f => f);
        var level = new Dictionary<FileRecord, (MatchLevel Level, string Why)>();
        FileRecord Root(FileRecord f) { while (parent[f] != f) f = parent[f] = parent[parent[f]]; return f; }
        void Join(FileRecord a, FileRecord b, MatchLevel l, string why)
        {
            var (x, y) = (Root(a), Root(b));
            if (x == y) return;
            var all = new[] { level.GetValueOrDefault(x, (MatchLevel.Exact, why)), level.GetValueOrDefault(y, (MatchLevel.Exact, why)), (l, why) };
            parent[y] = x;
            level[x] = all.OrderBy(v => v.Item1).First();
        }

        // Only files of the same size can be identical, and each is compared with one file of every set found so far.
        var sameSize = usable.GroupBy(f => f.Size).Where(g => g.Count() > 1).ToList();
        int done = 0, total = sameSize.Sum(g => g.Count());
        foreach (var g in sameSize)
        {
            var firsts = new List<FileRecord>();
            foreach (var f in g)
            {
                ct.ThrowIfCancellationRequested();
                if (firsts.FirstOrDefault(e => indexer.Identical(e, f, ct)) is { } same) Join(same, f, MatchLevel.Exact, "Identical files");
                else firsts.Add(f);
                progress?.Report(new("Looking for identical files", ++done, total));
            }
        }

        if (depth >= CheckDepth.SamePicture)
        {
            // One file of each identical set is enough, and only pictures of the same length can be the same.
            var reps = usable.Where(f => Root(f) == f).ToList();
            indexer.LoadImageHashesWhereLengthsMeet(reps, null, progress, ct);
            foreach (var g in reps.Where(f => f.ImageHash is not null).GroupBy(f => f.ImageHash))
                foreach (var f in g.Skip(1)) Join(g.First(), f, MatchLevel.SameDifferentTags, "Same picture, different tags");
        }

        HashSet<FileRecord> edited = [];
        if (depth == CheckDepth.Visual)
        {
            indexer.LoadInfo(usable, progress, ct);
            // Largest first, so each smaller copy is looked up among the better ones already seen.
            var reps = usable.Where(f => Root(f) == f).OrderByDescending(f => f.Info?.MegaPixels ?? 0).ThenByDescending(f => f.Size).ToList();
            var matches = new Matcher(indexer).MatchWithin(reps, progress, ct);
            foreach (var (a, m) in matches) Join(m.Existing, a, m.Level, m.Evidence);
            edited = matches.Values.Where(m => m.Edited).Select(m => Root(m.Existing)).ToHashSet();
        }

        var grouped = usable.GroupBy(Root).Where(g => g.Count() > 1).ToList();
        // Details only for the files listed, for choosing the best copy and putting them in order.
        if (depth < CheckDepth.Visual) indexer.LoadInfo(grouped.SelectMany(g => g).ToList(), progress, ct);
        return grouped
            .Select(g => new DuplicateGroup(level[g.Key].Level, g.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(), level[g.Key].Why, edited.Contains(g.Key)))
            .OrderByDescending(g => g.Level).ThenBy(g => g.Files[0].Path, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
