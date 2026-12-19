using System.Numerics;

namespace PhotoConsolidator.Core;

/// <summary>How sure the app must be before it calls something a compressed copy.</summary>
public enum Strictness { Strict, Normal, Loose }

/// <summary>Decides whether photos being brought in are already present in a set of existing photos.</summary>
public sealed class Matcher(Indexer indexer)
{
    /// <param name="Distance">Most fingerprint bits that may differ.</param>
    /// <param name="Confirm">Overall and worst-area likeness needed when time and camera agree.</param>
    /// <param name="Alone">The same without any metadata to support the match.</param>
    /// <param name="Edited">Average likeness of small areas, after lining up, for an edited version.</param>
    sealed record Limits(int Distance, (double Overall, double Worst) Confirm, (double Overall, double Worst) Alone, double Possible, double ClearWin, bool AlwaysInDetail, (double Mean, int Max) Video, double Edited);

    // Tuned on generated photos (see MatchingTests), then checked on over 2,000 real copies. Biased towards missing a match over making a false one.
    static readonly Dictionary<Strictness, Limits> Levels = new()
    {
        [Strictness.Strict] = new(24, (0.93, 0.65), (0.97, 0.85), 0.88, 0.015, true, (6, 14), 0.95),
        [Strictness.Normal] = new(31, (0.90, 0.55), (0.95, 0.75), 0.80, 0.010, false, (10, 22), 0.91),
        [Strictness.Loose] = new(31, (0.86, 0.50), (0.93, 0.70), 0.72, 0.008, false, (14, 28), 0.88)
    };
    readonly Limits _is = Levels[indexer.Strictness];

    public Dictionary<string, MatchResult> Match(IReadOnlyList<FileRecord> incoming, IReadOnlyList<FileRecord> existing,
        bool visual = true, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var results = new Dictionary<string, MatchResult>(StringComparer.OrdinalIgnoreCase);
        // A file is never a duplicate of itself, for example when moving within one collection.
        var incomingPaths = incoming.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pool = existing.Where(f => !incomingPaths.Contains(f.Path)).ToList();
        if (pool.Count == 0 || incoming.Count == 0) return results;

        // Tier 1: identical files.
        var bySize = pool.Where(f => f.Size > 0).ToLookup(f => f.Size);
        int done = 0;
        foreach (var f in incoming)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new("Looking for identical files", ++done, incoming.Count));
            if (f.Size == 0 || !bySize.Contains(f.Size)) continue;
            var hit = bySize[f.Size].FirstOrDefault(e => indexer.Identical(f, e, ct));
            if (hit is not null) results[f.Path] = new(MatchLevel.Exact, hit, MatchQuality.Same, "Identical files");
        }

        var left = incoming.Where(f => f.IsMedia && !f.OnlineOnly && !results.ContainsKey(f.Path)).ToList();
        var mediaPool = pool.Where(f => f.IsMedia && !f.OnlineOnly).ToList();
        if (left.Count == 0 || mediaPool.Count == 0) return results;

        indexer.LoadInfo(mediaPool, progress, ct);
        indexer.LoadInfo(left, progress, ct);
        // A video whose container was upgraded remembers the file it came from.
        var upgraded = mediaPool.Where(f => f.Info?.OriginalSha is not null).ToLookup(f => f.Info!.OriginalSize);
        foreach (var f in left)
            if (upgraded.Contains(f.Size) && indexer.Sha(f, ct) is { } sha && upgraded[f.Size].FirstOrDefault(e => e.Info!.OriginalSha == sha) is { } newer)
                results[f.Path] = new(MatchLevel.SameDifferentTags, newer, MatchQuality.Same, "The same video, already upgraded to a newer container");
        left.RemoveAll(f => results.ContainsKey(f.Path));
        indexer.LoadImageHashesWhereLengthsMeet(left, mediaPool, progress, ct);
        // Copies of one picture among the existing files must be known as such, or the visual check would see them as rivals.
        indexer.LoadImageHashesWhereLengthsMeet(mediaPool, null, progress, ct);
        var byImage = mediaPool.Where(f => f.ImageHash is not null).ToLookup(f => f.ImageHash!);
        foreach (var f in left)
            if (f.ImageHash is not null && byImage[f.ImageHash].FirstOrDefault() is { } hit)
                results[f.Path] = new(MatchLevel.SameDifferentTags, hit, MatchQuality.Same, "Same picture, different tags");
        FollowTheFilm(incoming, results);
        if (!visual) return results;

        // Edited versions are kept as photos in their own right.
        left = left.Where(f => !results.ContainsKey(f.Path) && !Takeout.IsEdited(f.Path)).ToList();
        if (left.Count == 0) return results;
        indexer.LoadVisuals(mediaPool, progress, ct);
        indexer.LoadVisuals(left, progress, ct);
        foreach (var (path, m) in MatchVisually(left, mediaPool, progress, ct)) results[path] = m;
        FollowTheFilm(incoming, results);
        return results;
    }

    /// <summary>
    /// For the badges: identical files, and the same picture with other tags, using what the catalog already knows about
    /// the existing files. An existing file is only opened to settle a size it shares with an incoming one.
    /// </summary>
    public Dictionary<string, MatchResult> Known(IReadOnlyList<FileRecord> incoming, IReadOnlyList<FileRecord> existing, CancellationToken ct = default)
    {
        var results = new Dictionary<string, MatchResult>(StringComparer.OrdinalIgnoreCase);
        var paths = incoming.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pool = existing.Where(f => f.Size > 0 && !f.OnlineOnly && !paths.Contains(f.Path)).ToList();
        if (pool.Count == 0 || incoming.Count == 0) return results;
        var bySize = pool.ToLookup(f => f.Size);
        foreach (var f in incoming)
        {
            ct.ThrowIfCancellationRequested();
            if (f.Size == 0 || !bySize.Contains(f.Size)) continue;
            if (bySize[f.Size].FirstOrDefault(e => indexer.Identical(f, e, ct)) is { } hit) results[f.Path] = new(MatchLevel.Exact, hit, MatchQuality.Same, "Identical files");
        }
        var left = incoming.Where(f => f.IsMedia && !f.OnlineOnly && !results.ContainsKey(f.Path)).ToList();
        if (left.Count == 0) return results;
        indexer.LoadKnownImageHashes(pool, ct);
        var known = pool.Where(f => f.ImageHash is not null).ToList();
        if (known.Count == 0) return results;
        // Where the catalog knows every picture length, only photos of a matching length need their picture read.
        if (known.All(f => f.PictureLength > 0))
        {
            indexer.LoadPictureLengths(left, null, ct);
            var lengths = known.Select(f => f.PictureLength).ToHashSet();
            left = left.Where(f => f.ImageHash is not null || lengths.Contains(f.PictureLength)).ToList();
        }
        indexer.LoadImageHashes(left, null, ct);
        var byImage = pool.Where(f => f.ImageHash is not null).ToLookup(f => f.ImageHash!);
        foreach (var f in left)
            if (f.ImageHash is not null && byImage[f.ImageHash].FirstOrDefault() is { } hit)
                results[f.Path] = new(MatchLevel.SameDifferentTags, hit, MatchQuality.Same, "Same picture, different tags");
        return results;
    }

    /// <summary>Later parts, menus and index files of a DVD mean nothing on their own, so they share the answer given for the film.</summary>
    static void FollowTheFilm(IReadOnlyList<FileRecord> incoming, Dictionary<string, MatchResult> results)
    {
        foreach (var dvd in incoming.Where(f => Dvd.IsFile(f.Path)).GroupBy(f => f.Folder, StringComparer.OrdinalIgnoreCase))
        {
            // An identical first part says nothing about the others; those are compared byte by byte themselves.
            MatchResult? Of(string? first) => first is not null && results.TryGetValue(first, out var m) && m.Level != MatchLevel.Exact ? m : null;
            var films = dvd.Select(f => Dvd.FirstPart(f.Path)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var all = films.Count > 0 && films.All(f => Of(f) is not null) ? films.Select(Of).MinBy(m => m!.Level) : null;
            foreach (var f in dvd)
                if (!results.ContainsKey(f.Path) && (Dvd.FirstPart(f.Path) is { } first ? Of(first) : all) is { } m)
                    results[f.Path] = m with { Evidence = "Belongs to a DVD. Its film: " + m.Evidence };
        }
    }

    /// <summary>Matches photos of one set against each other. Each is only compared with better ones earlier in the list.</summary>
    public Dictionary<FileRecord, MatchResult> MatchWithin(List<FileRecord> bestFirst, IProgress<Progress>? progress, CancellationToken ct)
    {
        indexer.LoadVisuals(bestFirst, progress, ct);
        var rank = new Dictionary<FileRecord, int>();
        for (int i = 0; i < bestFirst.Count; i++) rank[bestFirst[i]] = i;
        var left = bestFirst.Where(f => !Takeout.IsEdited(f.Path)).ToList();
        var found = MatchVisually(left, left, progress, ct, (f, e) => rank[e] < rank[f]);
        // Shots taken in the same second are normal in a collection. Only report those that really look the same.
        return left.Where(f => found.TryGetValue(f.Path, out var m) && !m.Evidence.StartsWith(NotClearly, StringComparison.Ordinal) && !m.Evidence.StartsWith(Neighbor, StringComparison.Ordinal))
            .ToDictionary(f => f, f => found[f.Path]);
    }

    const string NotClearly = "Same time, but not clearly the same shot", Neighbor = "Another photo matches this one better";

    sealed record Candidate(FileRecord Source, FileRecord Existing, int Distance, bool MetadataAgrees, bool TimeIsPrecise, int Quarters = 0);

    Dictionary<string, MatchResult> MatchVisually(List<FileRecord> left, List<FileRecord> pool, IProgress<Progress>? progress, CancellationToken ct, Func<FileRecord, FileRecord, bool>? allowed = null)
    {
        var byTime = pool.Where(f => HasTime(f)).ToLookup(f => TimeKey(f.Info!.Taken!.Value));
        var byLength = pool.Where(f => f.Kind == MediaKind.Video && f.Visual is not null && f.Info?.DurationSeconds is > 0).ToLookup(f => (int)f.Info!.DurationSeconds!.Value);
        var index = new FingerprintIndex();
        foreach (var f in pool) index.Add(f);

        var candidates = new Dictionary<FileRecord, List<Candidate>>();
        foreach (var f in left)
        {
            if (f.Visual is null) continue;
            var list = new List<Candidate>();
            if (HasTime(f))
            {
                // Same minute and second in any hour covers copies whose time zone was handled differently.
                foreach (var e in byTime[TimeKey(f.Info!.Taken!.Value)])
                {
                    if (e == f || e.Visual is null || allowed?.Invoke(f, e) == false || !MetadataAgrees(f, e)) continue;
                    int d = Visual.Distance(f.Visual.Hash, e.Visual.Hash);
                    if (d <= _is.Distance || f.Kind == MediaKind.Video) // videos are compared at several moments, not at this one
                        list.Add(new(f, e, d, true, f.Info.HasSubSeconds && e.Info!.HasSubSeconds && f.Info.Taken == e.Info.Taken));
                }
            }
            if (list.Count == 0)
                foreach (var (e, d) in index.Search(f.Visual.Hash).Where(x => x.File != f && x.Distance <= _is.Distance && allowed?.Invoke(f, x.File) != false).Take(20))
                    if (f.Kind == MediaKind.Video == (e.Kind == MediaKind.Video) && SameShape(f, e)) list.Add(new(f, e, d, false, false));
            // A quick movement or a fade from black at that one moment makes a copy look different, so videos of the same length get a second chance: several moments decide.
            if (list.Count == 0 && f.Kind == MediaKind.Video && f.Info?.DurationSeconds is { } seconds)
                foreach (var e in new[] { -1, 0, 1 }.SelectMany(s => byLength[(int)seconds + s]).Where(e => e != f && SameDuration(f, e) && allowed?.Invoke(f, e) != false)
                    .Select(e => (E: e, D: Visual.IsPlain(f.Visual) || Visual.IsPlain(e.Visual!) ? 72 : Visual.Distance(f.Visual.Hash, e.Visual!.Hash))).Where(x => x.D <= 72).OrderBy(x => x.D).Take(5))
                    list.Add(new(f, e.E, e.D, false, false));
            // Some programs turn the picture itself and leave no note of it.
            if (list.Count == 0 && f.Kind != MediaKind.Video)
                for (int q = 1; q <= 3; q++)
                    foreach (var (e, d) in index.Search(Visual.Turned(f.Visual.Hash, q)).Where(x => x.File != f && x.Distance <= _is.Distance && allowed?.Invoke(f, x.File) != false).Take(20))
                        if (e.Kind != MediaKind.Video && SameShape(f, e, q != 2)) list.Add(new(f, e, d, HasTime(f) && HasTime(e) && MetadataAgrees(f, e, q != 2), false, q));
            if (list.Count > 0) candidates[f] = list;
        }

        // How many different incoming pictures point at each existing one; more than one suggests a burst.
        var claims = candidates.Values.SelectMany(l => l.Where(c => c.MetadataAgrees)).GroupBy(c => c.Existing)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Source).Distinct().Count());

        var results = new Dictionary<string, MatchResult>(StringComparer.OrdinalIgnoreCase);
        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        int done = 0;
        void Confirm(FileRecord f)
        {
            var r = Decide(f, candidates[f], claims, ct, out var score);
            lock (results)
            {
                progress?.Report(new("Confirming matches", ++done, candidates.Count));
                if (r is null) return;
                results[f.Path] = r;
                scores[f.Path] = score;
            }
        }
        Parallel.ForEach(candidates.Keys.Where(f => f.Kind != MediaKind.Video), Indexer.ForPictures(ct), Confirm);
        // Videos one at a time: each comparison also remembers frames of the existing video.
        foreach (var f in candidates.Keys.Where(f => f.Kind == MediaKind.Video)) { ct.ThrowIfCancellationRequested(); Confirm(f); }
        int Turn(FileRecord f, FileRecord e) => candidates[f].First(c => c.Existing == e).Quarters;

        // One existing photo can only be the original of one shot. Keep the strongest claim.
        var bySource = left.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var g in results.Where(r => r.Value.Level == MatchLevel.CompressedCopy).GroupBy(r => r.Value.Existing.Path, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
        {
            var ranked = g.OrderByDescending(x => scores[x.Key]).ToList();
            var best = bySource[ranked[0].Key];
            foreach (var other in ranked.Skip(1))
            {
                var o = bySource[other.Key];
                var s = indexer.Compare(o, best, (Turn(o, other.Value.Existing) - Turn(best, other.Value.Existing) + 4) % 4);
                if (s is not null && o.Kind != MediaKind.Video && s.Overall >= _is.Alone.Overall && s.WorstArea >= _is.Alone.Worst || o.Kind == MediaKind.Video && SameVideo(best, o, ct).Alone) continue; // copies of each other
                results[other.Key] = other.Value with { Level = MatchLevel.Possible, Evidence = Neighbor + "; probably a neighboring shot" };
            }
        }
        FindEdited(left, pool, results, progress, ct, allowed);
        return results;
    }

    /// <summary>Fingerprints of a slightly cropped picture differ by up to this many bits. Unrelated ones differ by 90 or more.</summary>
    const int EditedDistance = 72;

    /// <summary>
    /// Last, for photos without a clear match: recolored, restored, retouched or slightly cropped versions.
    /// Near-identical shots can pass this too, so the result is only ever a possible match.
    /// </summary>
    void FindEdited(List<FileRecord> left, List<FileRecord> pool, Dictionary<string, MatchResult> results, IProgress<Progress>? progress, CancellationToken ct, Func<FileRecord, FileRecord, bool>? allowed)
    {
        static bool Usable(FileRecord f) => f.Visual is { } v && f.Kind != MediaKind.Video && !Visual.IsPlain(v);
        var open = left.Where(f => Usable(f) && (!results.TryGetValue(f.Path, out var r) || r is { Level: MatchLevel.Possible, Edited: false } && !r.Evidence.StartsWith(Neighbor, StringComparison.Ordinal))).ToList();
        var others = pool.Where(Usable).ToList();
        if (open.Count == 0 || others.Count == 0) return;
        // The index only finds close fingerprints. Comparing with all of them takes well under a millisecond per photo.
        var bits = new ulong[others.Count * 4];
        for (int i = 0; i < others.Count; i++) Buffer.BlockCopy(others[i].Visual!.Hash, 0, bits, i * 32, 32);
        int done = 0;
        Parallel.ForEach(open, Indexer.ForPictures(ct), f =>
        {
            var mine = new ulong[4];
            Buffer.BlockCopy(f.Visual!.Hash, 0, mine, 0, 32);
            var near = new List<(FileRecord E, int D)>();
            for (int i = 0, k = 0; i < others.Count; i++, k += 4)
            {
                int d = BitOperations.PopCount(mine[0] ^ bits[k]) + BitOperations.PopCount(mine[1] ^ bits[k + 1]) + BitOperations.PopCount(mine[2] ^ bits[k + 2]) + BitOperations.PopCount(mine[3] ^ bits[k + 3]);
                if (d <= EditedDistance && others[i] != f && allowed?.Invoke(f, others[i]) != false && MayBeEdited(f, others[i])) near.Add((others[i], d));
            }
            var best = near.OrderBy(x => x.D).Take(4).Select(x => (x.E, A: indexer.Agree(f, x.E, ct))).Where(x => x.A is not null && x.A.Detail >= _is.Edited && x.A.Overall >= 0.9).OrderByDescending(x => x.A!.Detail).FirstOrDefault();
            lock (results)
            {
                progress?.Report(new("Looking for edited versions", ++done, open.Count));
                if (best.A is null) return;
                bool colors = !Visual.SameColor(f.Visual!, best.E.Visual!);
                if (!colors && !best.A.Cropped && results.ContainsKey(f.Path)) return; // the earlier reason says it better
                var how = string.Join(" and ", new[] { colors ? "different colors" : null, best.A.Cropped ? "cropped" : null }.OfType<string>());
                results[f.Path] = Result(f, best.E, MatchLevel.Possible, $"Probably an edited version{(how == "" ? "" : $" ({how})")}; lined up, {best.A.Detail:P0} the same") with { Edited = true, Quality = MatchQuality.Same };
            }
        });
    }

    /// <summary>Two dates that differ mean two shots, and so does one date unless the names belong together: a burst has the same date throughout.</summary>
    static bool MayBeEdited(FileRecord f, FileRecord e)
    {
        if (!SameShape(f, e, within: 0.15)) return false;
        var (a, b) = (BaseName(f), BaseName(e));
        // DSC_0412 and DSC_0413 are two shots. An edited version keeps the number, or gets a name of another form.
        if (!a.Equals(b, StringComparison.OrdinalIgnoreCase) && Form(a) == Form(b)) return false;
        if (!HasTime(f) || !HasTime(e)) return true;
        return MetadataAgrees(f, e, anyShape: true) && TimeKey(f.Info!.Taken!.Value) == TimeKey(e.Info!.Taken!.Value) && (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase));
    }

    MatchResult? Decide(FileRecord f, List<Candidate> list, Dictionary<FileRecord, int> claims, CancellationToken ct, out double score)
    {
        score = 0;
        if (f.Kind == MediaKind.Video) return DecideVideo(f, list, ct, out score);

        var withMeta = list.Where(c => c.MetadataAgrees).ToList();
        if (withMeta.Count > 0)
        {
            var only = withMeta.Count == 1 ? withMeta[0] : null;
            bool clear = only is { Quarters: 0 } && claims.GetValueOrDefault(only.Existing) <= 1 &&
                         (only.TimeIsPrecise || BaseName(f).Equals(BaseName(only.Existing), StringComparison.OrdinalIgnoreCase));
            if (clear && !_is.AlwaysInDetail && !Visual.IsPlain(f.Visual!))
            {
                score = 1 - only!.Distance / 256.0;
                return Result(f, only.Existing, MatchLevel.CompressedCopy, $"Same time{CameraText(f, only.Existing)}, fingerprint {score:P0}");
            }
        }

        // Doubt: compare in detail.
        var ranked = list.Select(c => (C: c, S: indexer.Compare(f, c.Existing, c.Quarters))).Where(x => x.S is not null)
            .OrderByDescending(x => x.S!.Overall + x.S.WorstArea).ToList();
        if (ranked.Count == 0) return null;
        var (bc, bs) = ranked[0];
        score = bs!.Overall + bs.WorstArea;
        var text = $"detailed match {bs.Overall:P0}" + (bc.Quarters switch { 0 => "", 2 => ", upside down", _ => ", turned on its side" });
        if (bc.MetadataAgrees)
        {
            var good = bs.Overall >= _is.Confirm.Overall && bs.WorstArea >= _is.Confirm.Worst;
            // Two existing copies of one photo score alike; that is not a doubt about which shot it is.
            var rival = ranked.Skip(1).FirstOrDefault(x => x.C.Existing.ImageHash != bc.Existing.ImageHash || bc.Existing.ImageHash is null);
            bool wins = rival.S is null || score - (rival.S.Overall + rival.S.WorstArea) >= _is.ClearWin;
            if (good && wins && !Visual.IsPlain(f.Visual!)) return Result(f, bc.Existing, MatchLevel.CompressedCopy, $"Same time{CameraText(f, bc.Existing)}, {text}");
            return bs.Overall >= _is.Possible ? Result(f, bc.Existing, MatchLevel.Possible, $"{NotClearly} ({text})") : null;
        }
        bool nearPerfect = bs.Overall >= _is.Alone.Overall && bs.WorstArea >= _is.Alone.Worst;
        bool conflict = HasTime(f) && HasTime(bc.Existing);
        if (conflict) return nearPerfect ? Result(f, bc.Existing, MatchLevel.Possible, $"Looks the same but the dates differ ({text})") : null;
        if (nearPerfect && !Visual.IsPlain(f.Visual!)) return Result(f, bc.Existing, MatchLevel.CompressedCopy, $"No date to compare; {text}");
        return bs.Overall >= _is.Possible ? Result(f, bc.Existing, MatchLevel.Possible, $"Looks alike, no date to confirm ({text})") : null;
    }

    /// <param name="Compared">Moments where both videos show enough to compare.</param>
    /// <param name="Agree">How many of those look the same.</param>
    /// <param name="Alone">So alike, with so much happening, that no date is needed to be sure.</param>
    sealed record VideoLikeness(int Compared, int Agree, double Mean, bool Alone);

    VideoLikeness SameVideo(FileRecord a, FileRecord b, CancellationToken ct)
    {
        var (x, y) = indexer.Frames(a, b, ct);
        if (x.Length == 0 || x.Length != y.Length) return new(0, 0, 256, false);
        var both = Enumerable.Range(0, x.Length).Where(i => x[i].Length > 0 && y[i].Length > 0).ToList();
        if (both.Count == 0) return new(0, 0, 256, false);
        var far = both.Select(i => Visual.Distance(x[i], y[i])).ToList();
        // A moment can fall on a cut or a jerk, where a few frames earlier or later is another picture. Converters shift videos by as much. Look again before giving up on it.
        if (far.Count(d => d > _is.Distance) is > 0 and var off && off * 2 <= far.Count + 1)
            for (int k = 0; k < far.Count; k++)
                if (far[k] > _is.Distance)
                    far[k] = Math.Min(far[k], new[] { -0.12, -0.08, -0.04, 0.04, 0.08, 0.12 }.Min(by =>
                        VideoFrames.At(b.Path, b.Visual!.FramesFor * VideoFrames.Moments[both[k]] + by, 256, 256, ct) is { } near ? Visual.Distance(x[both[k]], Visual.Print(near).Hash) : 256));
        // A camera on a tripod gives many videos that look alike throughout. Only change within the video tells them apart.
        var shown = x.Where(h => h.Length > 0).ToList();
        bool moves = shown.Skip(1).Any(h => Visual.Distance(shown[0], h) > 40);
        return new(far.Count, far.Count(d => d <= _is.Distance), far.Average(), moves && far.Count >= 4 && far.Average() <= _is.Video.Mean && far.Max() <= _is.Video.Max);
    }

    /// <summary>Compares length, date and several moments of the videos.</summary>
    MatchResult? DecideVideo(FileRecord f, List<Candidate> list, CancellationToken ct, out double score)
    {
        score = 0;
        var best = list.Where(c => c.MetadataAgrees || SameDuration(f, c.Existing)).Select(c => (C: c, S: SameVideo(f, c.Existing, ct)))
            .OrderByDescending(x => x.C.MetadataAgrees).ThenBy(x => x.S.Mean).FirstOrDefault();
        if (best.C is null) return null;
        var (c, s) = best;
        score = 1 - s.Mean / 256;
        var text = $"{s.Agree} of {s.Compared} moments look the same";
        if (s.Compared == 0) return Result(f, c.Existing, MatchLevel.Possible, "Same length and a similar picture, but too little could be compared");
        bool all = s.Agree == s.Compared;
        if (c.MetadataAgrees && all && s.Compared >= 3) return Result(f, c.Existing, MatchLevel.CompressedCopy, $"Same time and length{CameraText(f, c.Existing)}, {text}");
        if (s.Agree * 2 < s.Compared) return null;
        if (HasTime(f) && HasTime(c.Existing) && !c.MetadataAgrees) return all ? Result(f, c.Existing, MatchLevel.Possible, $"Same length, but the dates differ ({text})") : null;
        if (s.Alone) return Result(f, c.Existing, MatchLevel.CompressedCopy, $"No date to compare; same length, {text}");
        return Result(f, c.Existing, MatchLevel.Possible, $"Same length, but not certain ({text})");
    }

    /// <summary>Compares the overall color. Where a video is still dark at the usual moment, the middle says more.</summary>
    static bool SameColor(FileRecord f, FileRecord e)
    {
        if (f.Kind != MediaKind.Video || !Visual.IsPlain(f.Visual!) && !Visual.IsPlain(e.Visual!)) return Visual.SameColor(f.Visual!, e.Visual!);
        double middle = (f.Info?.DurationSeconds ?? 0) / 2;
        return VideoFrames.At(f.Path, middle, 256, 256) is not { } a || VideoFrames.At(e.Path, middle, 256, 256) is not { } b || Visual.SameColor(Visual.Print(a), Visual.Print(b));
    }

    static MatchResult Result(FileRecord f, FileRecord e, MatchLevel level, string evidence)
    {
        bool edited = false;
        if (level == MatchLevel.CompressedCopy && !SameColor(f, e))
        {
            (level, evidence) = (MatchLevel.Possible, "Same shot but the colors differ; probably an edited version");
            edited = true;
        }
        if (f.Info?.Damage is not null) evidence += "; THIS FILE IS DAMAGED";
        if (e.Info?.Damage is not null) evidence += "; THE EXISTING COPY IS DAMAGED";
        return new(level, e, edited ? MatchQuality.Same : Quality(f, e), evidence, edited);
    }

    public static MatchQuality Quality(FileRecord source, FileRecord existing)
    {
        // However large a file is, half a photo is not the better one.
        if (source.Info?.Damage is null != existing.Info?.Damage is null) return source.Info?.Damage is null ? MatchQuality.SourceIsBetter : MatchQuality.ExistingIsBetter;
        if (source.Kind != existing.Kind)
        {
            if (source.Kind == MediaKind.Raw) return MatchQuality.SourceIsBetter;
            if (existing.Kind == MediaKind.Raw) return MatchQuality.ExistingIsBetter;
        }
        double a = source.Info?.MegaPixels ?? 0, b = existing.Info?.MegaPixels ?? 0;
        if (a > 0 && b > 0 && a > b * 1.05) return MatchQuality.SourceIsBetter;
        if (a > 0 && b > 0 && b > a * 1.05) return MatchQuality.ExistingIsBetter;
        if (Path.GetExtension(source.Path).Equals(Path.GetExtension(existing.Path), StringComparison.OrdinalIgnoreCase) && !Dvd.IsFile(source.Path) && !Dvd.IsFile(existing.Path))
        {
            if (source.Size > existing.Size * 1.15) return MatchQuality.SourceIsBetter;
            if (existing.Size > source.Size * 1.15) return MatchQuality.ExistingIsBetter;
        }
        return MatchQuality.Same;
    }

    static bool HasTime(FileRecord f) =>
        f.Info is { Taken: not null, LowConfidenceDate: false, ApproximateTo: null } i && i.TakenFrom is DateSource.Embedded or DateSource.Sidecar or DateSource.Takeout
        || f.Info is { TakenFrom: DateSource.FileName, Taken: { } t } && t.TimeOfDay != TimeSpan.Zero;

    static (DateTime, int) TimeKey(DateTime t) => (DateTime.MinValue, t.Minute * 60 + t.Second);

    static bool MetadataAgrees(FileRecord a, FileRecord b, bool onItsSide = false, bool anyShape = false)
    {
        if (a.Kind == MediaKind.Video != (b.Kind == MediaKind.Video)) return false;
        var diff = (Trim(a.Info!.Taken!.Value) - Trim(b.Info!.Taken!.Value)).Duration();
        if (diff > TimeSpan.FromHours(14)) return false;
        if (a.Info.HasSubSeconds && b.Info.HasSubSeconds && a.Info.Taken.Value.Millisecond != b.Info.Taken.Value.Millisecond) return false;
        if (a.Info.CameraModel is { } ca && b.Info.CameraModel is { } cb && !ca.Equals(cb, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.Kind == MediaKind.Video && !SameDuration(a, b)) return false;
        return anyShape || SameShape(a, b, onItsSide);
        static DateTime Trim(DateTime d) => new(d.Ticks - d.Ticks % TimeSpan.TicksPerSecond);
    }

    static bool SameDuration(FileRecord a, FileRecord b) =>
        a.Info?.DurationSeconds is { } x && b.Info?.DurationSeconds is { } y && x > 0 && Math.Abs(x - y) <= 0.5;

    static bool SameShape(FileRecord a, FileRecord b, bool onItsSide = false, double within = 0.02)
    {
        double Ratio(FileRecord f)
        {
            if (f.Info is not { Width: > 0, Height: > 0 } i) return 0;
            return i.Orientation >= 5 ? (double)i.Height / i.Width : (double)i.Width / i.Height;
        }
        // Copies of one video are often stored with differently shaped dots. Length and several moments say more.
        if (a.Kind == MediaKind.Video) return true;
        double x = Ratio(a), y = Ratio(b);
        if (onItsSide && x > 0) x = 1 / x;
        return x == 0 || y == 0 || Math.Abs(x / y - 1) < within;
    }

    static string Form(string name) => System.Text.RegularExpressions.Regex.Replace(name.ToUpperInvariant(), "[0-9]+", "#");
    static string BaseName(FileRecord f) => Path.GetFileNameWithoutExtension(f.Path);
    static string CameraText(FileRecord a, FileRecord b) => a.Info?.CameraModel is not null && b.Info?.CameraModel is not null ? " and camera" : "";
}
