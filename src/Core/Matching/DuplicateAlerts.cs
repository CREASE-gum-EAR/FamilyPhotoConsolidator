namespace PhotoConsolidator.Core;

/// <summary>Checks each collection for duplicates and works out which ones the user has not dealt with yet.</summary>
public sealed class DuplicateAlerts(Indexer indexer)
{
    public sealed record Alert(string Collection, DuplicateGroup Group);
    public sealed record Report(List<Alert> Alerts, int OnlineOnly, List<ScanProblem> Problems, List<FileRecord> Files);

    /// <summary>Reads one collection in full, with all its subfolders. Only run when the user asks for it, from the Advanced menu.</summary>
    public Report Check(string collection, bool visual, IProgress<Progress>? progress = null, CancellationToken ct = default) =>
        Check(collection, visual ? CheckDepth.Visual : CheckDepth.SamePicture, progress, ct);

    public Report Check(string collection, CheckDepth depth, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var problems = new List<ScanProblem>();
        var alerts = new List<Alert>();
        if (!Directory.Exists(collection)) { problems.Add(new(collection, "Collection not available; is the drive connected?")); return new(alerts, 0, problems, []); }
        progress?.Report(new("Listing the files in the collection", 0, 0));
        var all = Scanner.Files(collection, true, problems, ct).ToList();
        alerts.AddRange(Find(collection, all, depth, progress, ct));
        return new(alerts, all.Count(f => f.OnlineOnly && f.IsMedia), problems, all);
    }

    /// <summary>The groups among files already listed, without those the user ignores. Used by the automatic check after each listing.</summary>
    public List<Alert> Find(string collection, IReadOnlyList<FileRecord> files, CheckDepth depth, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var ignored = indexer.Catalog.Ignored().Select(i => Count(i.Contents)).ToList();
        return new DuplicateFinder(indexer).Find(files, depth, progress, ct).Where(g => !IsIgnored(g, ignored)).Select(g => new Alert(collection, g)).ToList();
    }

    public void Ignore(DuplicateGroup g) =>
        indexer.Catalog.Ignore(Contents(g), $"{g.Files.Count} copies: {g.Files[0].Path}");

    /// <summary>Ignoring follows the content, so moves and renames do not matter, but one more copy does.</summary>
    string[] Contents(DuplicateGroup g) => g.Files.Select(f => indexer.Sha(f) ?? "path:" + f.Path).ToArray();

    bool IsIgnored(DuplicateGroup g, List<Dictionary<string, int>> ignored)
    {
        if (ignored.Count == 0) return false;
        var mine = Count(Contents(g));
        return ignored.Any(i => mine.All(kv => i.GetValueOrDefault(kv.Key) >= kv.Value));
    }

    static Dictionary<string, int> Count(IEnumerable<string> s) => s.GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
}
