using System.Security.Cryptography;

namespace PhotoConsolidator.Core;

public sealed record StepProgress(int Done, int Total, long Bytes, long TotalBytes, string Current);

public sealed record OperationResult(long Id, string Status, IReadOnlyList<Step> Steps)
{
    public int Count(StepStatus s) => Steps.Count(x => x.Status == s && x.Kind is not (StepKind.CreateFolder or StepKind.RemoveFolder));
}

/// <summary>Carries out a confirmed plan exactly, logging each step before and after so it can be resumed or undone.</summary>
public sealed class Executor(Catalog catalog, ITrash trash)
{
    readonly ManualResetEventSlim _running = new(true);

    public void Pause() => _running.Reset();
    public void Continue() => _running.Set();

    /// <summary>For tests: called before each step.</summary>
    internal Action<Step>? BeforeStep { get; set; }
    /// <summary>For tests: called after a copy is written and before it is verified.</summary>
    internal Action<string>? AfterCopyWritten { get; set; }

    public OperationResult Run(Confirmation confirmation, IProgress<StepProgress>? progress = null, CancellationToken ct = default)
    {
        if (confirmation.Used) throw new InvalidOperationException("This confirmation has already been used.");
        confirmation.Used = true;
        var plan = confirmation.Plan;
        var id = catalog.BeginOperation(plan.Title, plan.Steps, plan.UndoesOperation);
        return Continue(id, plan.Steps, plan.UndoesOperation, progress, ct);
    }

    /// <summary>Operations cut short by a crash, a cancel or a lost drive.</summary>
    public List<Catalog.OperationEntry> Interrupted() => catalog.Operations().Where(o => o.Status is "running" or "cancelled").ToList();

    /// <summary>Carries on with an operation the user already confirmed.</summary>
    public OperationResult Resume(long operation, IProgress<StepProgress>? progress = null, CancellationToken ct = default)
    {
        var entry = catalog.Operations(int.MaxValue).First(o => o.Id == operation);
        return Continue(operation, catalog.Steps(operation), entry.Undoes, progress, ct);
    }

    /// <summary>Leaves an interrupted operation as it is. What was done can still be undone.</summary>
    public void Abandon(long operation)
    {
        foreach (var s in catalog.Steps(operation).Where(s => s.Status == StepStatus.Running)) CleanPartial(operation, s);
        catalog.EndOperation(operation, "stopped");
    }

    OperationResult Continue(long id, IReadOnlyList<Step> steps, long? undoes, IProgress<StepProgress>? progress, CancellationToken ct)
    {
        long total = steps.Sum(s => s.Size), bytes = 0;
        int done = 0;
        catalog.EndOperation(id, "running");
        foreach (var s in steps)
        {
            if (s.Status is StepStatus.Pending or StepStatus.Running)
            {
                _running.Wait(CancellationToken.None);
                if (ct.IsCancellationRequested) { catalog.EndOperation(id, "cancelled"); return new(id, "cancelled", steps); }
                BeforeStep?.Invoke(s);
                progress?.Report(new(done, steps.Count, bytes, total, s.Dest ?? s.Source));
                bool resumed = s.Status == StepStatus.Running;
                s.Status = StepStatus.Running;
                catalog.UpdateStep(id, s);
                try
                {
                    if (resumed) CleanPartial(id, s);
                    s.Detail = null;
                    if (!(resumed && AlreadyDone(id, s))) Do(id, s, resumed, ct);
                    if (s.Status == StepStatus.Running) s.Status = StepStatus.Done;
                }
                catch (OperationCanceledException)
                {
                    CleanPartial(id, s);
                    s.Status = StepStatus.Pending;
                    catalog.UpdateStep(id, s);
                    catalog.EndOperation(id, "cancelled");
                    return new(id, "cancelled", steps);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or CryptographicException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    CleanPartial(id, s);
                    (s.Status, s.Detail) = (StepStatus.Failed, e is UnauthorizedAccessException
                        ? "Windows refused access. Your account may not be allowed to change this folder, for example on a read-only network share. " + e.Message
                        : e.Message);
                }
                catalog.UpdateStep(id, s);
            }
            done++;
            bytes += s.Size;
        }
        progress?.Report(new(steps.Count, steps.Count, total, total, ""));
        catalog.EndOperation(id, "done");
        if (undoes is { } u) catalog.EndOperation(u, "undone");
        return new(id, "done", steps);
    }

    /// <summary>After a crash: did the step finish before its completion was recorded?</summary>
    bool AlreadyDone(long op, Step s)
    {
        switch (s.Kind)
        {
            case StepKind.Edit or StepKind.Unedit:
                var patch = s.Kind == StepKind.Edit ? PatchFile(op, s) : s.Payload!;
                if (!File.Exists(patch) || !File.Exists(s.Source)) return false;
                FilePatch.Header h;
                try { h = FilePatch.Read(patch); } catch (IOException) { return false; } // cut off while it was written, so before the swap
                if (Hashing.Sha256(s.Source) != (s.Kind == StepKind.Edit ? h.EditedSha : h.OriginalSha)) return false;
                var now = Scanner.Describe(s.Source)!;
                (s.Size, s.ModifiedUtc) = (now.Size, now.ModifiedUtc);
                return true;
            case StepKind.NewSidecar or StepKind.Upgrade:
                // The final name is only given to a finished, verified file, and nothing had that name before.
                if (!File.Exists(s.Dest!)) return false;
                Finish(s);
                if (s.Kind == StepKind.Upgrade && catalog.Reviews().All(r => !PathRules.Same(r.Upgraded, s.Dest!))) catalog.AddReview(s.Source, s.Dest!);
                return true;
            case StepKind.CreateFolder: return Directory.Exists(s.Source);
            case StepKind.RemoveFolder: return !Directory.Exists(s.Source);
            case StepKind.Restore: return File.Exists(s.Dest!) && !File.Exists(s.TrashPath);
            case StepKind.Delete: return false; // if the file is gone it is reported as skipped, since its whereabouts are unknown
            case StepKind.Move:
                if (File.Exists(s.Source)) return false;
                return File.Exists(s.Dest!) && new FileInfo(s.Dest!).Length == s.Size;
            default:
                return false;
        }
    }

    void Do(long op, Step s, bool resumed, CancellationToken ct)
    {
        switch (s.Kind)
        {
            case StepKind.CreateFolder:
                // Only folders this operation really made may be removed again by undo.
                if (Directory.Exists(s.Source)) { Skip(s, "Already exists"); return; }
                Directory.CreateDirectory(s.Source);
                return;

            case StepKind.RemoveFolder:
                if (!Directory.Exists(s.Source)) { Skip(s, "Already gone"); return; }
                if (Directory.EnumerateFileSystemEntries(s.Source).Any()) { Skip(s, "Not empty, so kept"); return; }
                Directory.Delete(s.Source);
                return;

            case StepKind.Restore:
                if (File.Exists(s.Dest!)) { Skip(s, "Another file now has this name"); return; }
                if (!File.Exists(s.TrashPath)) { Skip(s, "No longer in the Recycle Bin or holding folder"); return; }
                trash.Restore(s.TrashPath!, s.Dest!);
                return;

            case StepKind.Delete:
                if (Changed(s)) return;
                s.TrashPath = trash.Delete(s.Source);
                return;

            case StepKind.Copy:
            case StepKind.Move:
                if (Changed(s)) return;
                bool caseOnly = string.Equals(s.Source, s.Dest, StringComparison.OrdinalIgnoreCase);
                if (!caseOnly && File.Exists(s.Dest!))
                {
                    // Cut off after the copy got its final name: finish the job instead of copying again.
                    if (resumed && (!s.Overwrite || s.TrashPath is not null) && SameContent(s))
                    {
                        if (s.Kind == StepKind.Move) RemoveOriginal(s);
                        return;
                    }
                    if (!s.Overwrite) { Skip(s, "A file with this name appeared after the preview"); return; }
                }
                if (s.Kind == StepKind.Move && PathRules.SameVolume(s.Source, s.Dest!))
                {
                    if (s.Overwrite && File.Exists(s.Dest!)) MoveAside(op, s);
                    File.Move(s.Source, s.Dest!, overwrite: false);
                    return;
                }
                var partial = Partial(op, s);
                CopyVerified(s, partial, ct);
                if (s.Overwrite && File.Exists(s.Dest!)) MoveAside(op, s);
                File.Move(partial, s.Dest!, overwrite: false);
                if (s.Kind == StepKind.Move) RemoveOriginal(s);
                return;

            case StepKind.Edit: if (!Changed(s)) EditTags(op, s, ct); return;
            case StepKind.Unedit: if (!Changed(s)) RestoreTags(op, s); return;
            case StepKind.NewSidecar: if (!Changed(s)) CreateSidecar(op, s, ct); return;
            case StepKind.Upgrade: if (!Changed(s)) UpgradeVideo(op, s, ct); return;
        }
    }

    // ---- tags ----

    static EditPayload Instructions(Step s) => System.Text.Json.JsonSerializer.Deserialize<EditPayload>(s.Payload!)!;
    string PatchFile(long op, Step s) => Path.Combine(catalog.UndoFolder, $"{op}-{s.Seq}.bin");

    /// <summary>The edited copy is checked completely before it takes the place of the original.</summary>
    void EditTags(long op, Step s, CancellationToken ct)
    {
        var p = Instructions(s);
        var temp = Partial(op, s);
        WriteTags(s.Source, temp, p.Args, ct);
        AfterCopyWritten?.Invoke(temp);
        if (!s.Source.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase)) CheckPicture(s.Source, temp, ct);
        CheckTags(temp, p, ct);
        FilePatch.Create(s.Source, temp, PatchFile(op, s));
        CheckStored(temp, FilePatch.Read(PatchFile(op, s)).EditedSha, ct);
        Swap(s, temp, p.FileTimeUtc, null);
    }

    /// <summary>ExifTool refuses a JPEG named .heic and the like, so such a file is edited under a fitting temporary name. It keeps its own name.</summary>
    static void WriteTags(string source, string temp, string[] args, CancellationToken ct)
    {
        var real = FileTypes.TrueExtension(source);
        if (real == Path.GetExtension(source).ToLowerInvariant()) { Tools.ExifTool.Write(source, temp, args, ct); return; }
        var (before, after) = (Beside(temp, "in", real), Beside(temp, "out", real));
        try
        {
            File.Copy(source, before, true);
            File.SetAttributes(before, FileAttributes.Normal);
            Tools.ExifTool.Write(before, after, args, ct);
            File.Move(after, temp, true);
        }
        finally { foreach (var f in new[] { before, after }) try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    static string Beside(string temp, string prefix, string ext) => Path.Combine(Path.GetDirectoryName(temp)!, $"{prefix}-{Path.GetFileName(temp)}{ext}");

    void RestoreTags(long op, Step s)
    {
        var temp = Partial(op, s);
        var h = FilePatch.Rebuild(s.Source, s.Payload!, temp);
        CheckStored(temp, h.OriginalSha, CancellationToken.None);
        Swap(s, temp, h.ModifiedUtc, h.CreatedUtc);
    }

    static void CheckPicture(string original, string edited, CancellationToken ct)
    {
        var before = Hashing.ImageData(original, ct) ?? Tools.ExifTool.DataHash(original, ct);
        var after = Hashing.ImageData(edited, ct) ?? Tools.ExifTool.DataHash(edited, ct);
        if (before is null || after is null) throw new IOException("The app cannot verify this file after a change, so it was left as it is.");
        if (before != after) throw new IOException("The picture data would have changed, so the file was left as it is.");
    }

    static void CheckTags(string file, EditPayload p, CancellationToken ct)
    {
        if (!Tools.ExifTool.Read([file], ct).TryGetValue(file, out var now)) throw new IOException("The edited copy could not be read back, so the file was left as it is.");
        var missing = p.Expect.Where(e => !TagMap.Same(e.Key, e.Value, now.Value(e.Key))).Select(e => e.Key.ToString()).ToList();
        missing.AddRange((p.ExpectRaw ?? []).Where(e => !TagMap.SameRaw(e.Value, now.Raw(e.Key))).Select(e => e.Key));
        if (missing.Count > 0) throw new IOException($"The file did not accept {string.Join(", ", missing)}, so it was left as it is.");
    }

    /// <summary>Puts the finished file in place in one step, so there is never a moment without a complete file.</summary>
    static void Swap(Step s, string temp, DateTime? modifiedUtc, DateTime? createdUtc)
    {
        var old = new FileInfo(s.Source);
        var attributes = old.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive);
        var modified = modifiedUtc ?? old.LastWriteTimeUtc;
        // Same size and same time would make the change invisible to backup programs and to this app's own cache.
        if (modifiedUtc is null && new FileInfo(temp).Length == old.Length) modified = modified.AddSeconds(2);
        Flush(temp);
        SetTimes(temp, createdUtc ?? modifiedUtc ?? old.CreationTimeUtc, modified);
        if ((old.Attributes & FileAttributes.ReadOnly) != 0) old.Attributes &= ~FileAttributes.ReadOnly;
        File.Move(temp, s.Source, overwrite: true);
        if (attributes != 0) File.SetAttributes(s.Source, attributes);
        // Recorded so that undo can tell whether the file was changed again later.
        var now = Scanner.Describe(s.Source)!;
        (s.Size, s.ModifiedUtc) = (now.Size, now.ModifiedUtc);
    }

    /// <summary>The checks before this may have been answered from memory. This one asks the drive what it really stored.</summary>
    static void CheckStored(string temp, string expected, CancellationToken ct)
    {
        Flush(temp);
        if (Integrity.Sha256FromDrive(temp, ct) != expected) throw new IOException("The drive did not store the new file correctly, so the original was left as it is.");
    }

    static void Flush(string path) { using var f = new FileStream(path, FileMode.Open, FileAccess.Write); f.Flush(flushToDisk: true); }

    static void SetTimes(string path, DateTime created, DateTime modified)
    {
        // A drive that cannot store a very old date keeps the current one; the tags inside the file are what counts.
        try { File.SetCreationTimeUtc(path, created); File.SetLastWriteTimeUtc(path, modified); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IOException) { }
    }

    void CreateSidecar(long op, Step s, CancellationToken ct)
    {
        if (File.Exists(s.Dest!)) { Skip(s, "A sidecar appeared after the preview"); return; }
        var p = Instructions(s);
        var temp = Partial(op, s);
        Tools.ExifTool.CreateSidecar(temp, p.Args, ct);
        CheckTags(temp, p, ct);
        Flush(temp);
        File.Move(temp, s.Dest!, overwrite: false);
        Finish(s);
        if (p.FileTimeUtc is { } t) SetTimes(s.Source, t, t);
    }

    void UpgradeVideo(long op, Step s, CancellationToken ct)
    {
        if (File.Exists(s.Dest!)) { Skip(s, "A file with this name appeared after the preview"); return; }
        var p = Instructions(s);
        var temp = Partial(op, s);
        var raw = Path.Combine(Path.GetDirectoryName(temp)!, "r-" + Path.GetFileName(temp));
        try
        {
            if (p.Parts?.FirstOrDefault(x => Scanner.Describe(x.Path) is not { } now || now.Size != x.Size || now.ModifiedUtc != x.ModifiedUtc) is { } part) { Skip(s, $"{Path.GetFileName(part.Path)} changed after the preview"); return; }
            var source = Dvd.Input(s.Source, p.Film) ?? throw new IOException("The film is no longer in this disc image.");
            Containers.Rewrap(source, raw, ct);
            AfterCopyWritten?.Invoke(raw);
            string[] origin = [$"-XMP-fpc:OriginalSha256={Hashing.Sha256(s.Source, ct)}", $"-XMP-fpc:OriginalSize={s.Size}", $"-XMP-fpc:OriginalName={Path.GetFileName(s.Source)}"];
            Tools.ExifTool.Write(raw, temp, [.. p.Args, .. origin], ct);
            CheckTags(temp, p, ct);
            if (Containers.Compare(source, temp, ct) is { } difference) throw new IOException($"The new file was discarded because {difference}. The original is untouched.{(p.Args.Any() ? " To keep the tags in a file beside it instead, repeat this without the upgrade." : "")}");
        }
        finally { try { File.Delete(raw); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        var old = new FileInfo(s.Source);
        CheckStored(temp, Hashing.Sha256(temp, ct), ct);
        SetTimes(temp, p.FileTimeUtc ?? old.CreationTimeUtc, p.FileTimeUtc ?? old.LastWriteTimeUtc);
        File.Move(temp, s.Dest!, overwrite: false);
        catalog.AddReview(s.Source, s.Dest!);
        Finish(s);
    }

    static void Finish(Step s) { var now = Scanner.Describe(s.Dest!)!; (s.Size, s.ModifiedUtc) = (now.Size, now.ModifiedUtc); }

    /// <summary>Last part of a move between drives, reached only once the copy is verified and in place.</summary>
    static void RemoveOriginal(Step s)
    {
        if (Scanner.Describe(s.Source) is { } now && (now.Size != s.Size || now.ModifiedUtc != s.ModifiedUtc))
        { s.Detail = "Copied, but the original changed meanwhile and was kept"; return; }
        File.SetAttributes(s.Source, FileAttributes.Normal);
        File.Delete(s.Source);
    }

    /// <summary>The replaced file goes to the Recycle Bin. Its location is recorded at once, in case the next moment fails.</summary>
    void MoveAside(long op, Step s)
    {
        s.TrashPath = trash.Delete(s.Dest!);
        catalog.UpdateStep(op, s);
    }

    static void Skip(Step s, string why) => (s.Status, s.Detail) = (StepStatus.Skipped, why);

    /// <summary>What was previewed is what runs: a file that changed since then is left alone.</summary>
    static bool Changed(Step s)
    {
        var now = Scanner.Describe(s.Source);
        if (now is null) { Skip(s, "The file is no longer there"); return true; }
        if (now.Size != s.Size || now.ModifiedUtc != s.ModifiedUtc) { Skip(s, "The file changed after the preview"); return true; }
        return false;
    }

    static bool SameContent(Step s) =>
        new FileInfo(s.Dest!).Length == s.Size && Hashing.Sha256(s.Source) == Hashing.Sha256(s.Dest!);

    static string Partial(long op, Step s) =>
        Path.Combine(Path.GetDirectoryName(s.Dest ?? s.Source)!, $"{op}-{s.Seq}{PathRules.PartialMarker}" +
            (s.Kind is StepKind.Copy or StepKind.Move ? "" : Path.GetExtension(s.Dest ?? s.Source))); // ExifTool goes by the file type

    static void CleanPartial(long op, Step s)
    {
        if (s.Kind is not (StepKind.Copy or StepKind.Move or StepKind.Edit or StepKind.Unedit or StepKind.NewSidecar or StepKind.Upgrade)) return;
        try { File.Delete(Partial(op, s)); if (s.Kind == StepKind.Edit) foreach (var f in Directory.GetFiles(Path.GetDirectoryName(s.Source)!, $"*-{Path.GetFileName(Partial(op, s))}.*").Where(f => Path.GetFileName(f).StartsWith("in-", StringComparison.Ordinal) || Path.GetFileName(f).StartsWith("out-", StringComparison.Ordinal))) File.Delete(f); if (s.Kind == StepKind.Upgrade) File.Delete(Path.Combine(Path.GetDirectoryName(s.Dest!)!, "r-" + Path.GetFileName(Partial(op, s)))); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void CopyVerified(Step s, string partial, CancellationToken ct)
    {
        string sourceHash;
        using (var input = Hashing.OpenRead(s.Source))
        using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.WriteThrough))
        using (var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[1 << 20];
            int n;
            while ((n = input.Read(buf)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                h.AppendData(buf, 0, n);
                output.Write(buf, 0, n);
            }
            output.Flush(flushToDisk: true);
            sourceHash = Convert.ToHexString(h.GetHashAndReset());
        }
        AfterCopyWritten?.Invoke(partial);
        if (Integrity.Sha256FromDrive(partial, ct) != sourceHash) throw new IOException("The copy did not match the original, so it was discarded.");
        var from = new FileInfo(s.Source);
        File.SetCreationTimeUtc(partial, from.CreationTimeUtc);
        File.SetLastWriteTimeUtc(partial, from.LastWriteTimeUtc);
        var keep = from.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden);
        if (keep != 0) File.SetAttributes(partial, keep);
    }

    // ---- undo ----

    /// <summary>The newest operation that has not been undone, or null.</summary>
    public Catalog.OperationEntry? NextToUndo() => ToUndo().FirstOrDefault();

    IEnumerable<Catalog.OperationEntry> ToUndo() => catalog.Operations().Where(o => o.Undoes is null && o.Status is "done" or "stopped" or "cancelled" && o.Undoes is null);

    /// <summary>
    /// The dry run for the newest operation that can still be undone. One with nothing left to restore, for example because
    /// its undo data was cleared, must not block the older ones; the dry run names those that were passed over.
    /// </summary>
    public OperationPlan? PlanNextUndo(FolderRules rules)
    {
        OperationPlan? newest = null;
        var passed = new List<string>();
        foreach (var o in ToUndo())
        {
            var plan = PlanUndo(o, rules);
            newest ??= plan;
            if (plan.Steps.Count == 0) { passed.Add($"\"{o.Title}\" of {o.Started:g}"); continue; }
            if (passed.Count == 0) return plan;
            plan.Notes.Insert(0, $"{passed.Count} newer operation(s) can no longer be undone and were passed over: {string.Join(", ", passed.Take(3))}{(passed.Count > 3 ? " and others" : "")}.");
            return plan.Recalculate();
        }
        return newest;
    }

    /// <summary>Builds a dry run that reverses an operation. Like everything else, it needs confirming.</summary>
    public OperationPlan PlanUndo(Catalog.OperationEntry entry, FolderRules rules)
    {
        var steps = new List<Step>();
        var notes = new List<string>();
        int lost = 0;
        // Files that earlier undo steps will have put in place by the time a later one runs (name swaps use temporary names).
        var willExist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in catalog.Steps(entry.Id).Where(s => s.Status == StepStatus.Done).Reverse())
        {
            switch (s.Kind)
            {
                case StepKind.CreateFolder:
                    steps.Add(new Step { Kind = StepKind.RemoveFolder, Source = s.Source });
                    break;
                case StepKind.RemoveFolder:
                    steps.Add(new Step { Kind = StepKind.CreateFolder, Source = s.Source });
                    break;
                case StepKind.Restore or StepKind.Unedit:
                    break;
                case StepKind.Edit:
                    var edited = Scanner.Describe(s.Source);
                    if (edited is null || edited.Size != s.Size || edited.ModifiedUtc != s.ModifiedUtc || rules.IsProtected(s.Source) || !File.Exists(PatchFile(entry.Id, s))) lost++;
                    else steps.Add(new Step { Kind = StepKind.Unedit, Source = s.Source, Size = edited.Size, ModifiedUtc = edited.ModifiedUtc, Payload = PatchFile(entry.Id, s) });
                    break;
                case StepKind.NewSidecar or StepKind.Upgrade:
                    var made = Scanner.Describe(s.Dest!);
                    // If the original is gone, the new video is the only one left and must stay.
                    if (made is null || made.Size != s.Size || rules.IsProtected(s.Dest!) || !File.Exists(s.Source)) lost++;
                    else steps.Add(new Step { Kind = StepKind.Delete, Source = s.Dest!, Size = made.Size, ModifiedUtc = made.ModifiedUtc });
                    break;
                case StepKind.Delete:
                    if (Restorable(s.TrashPath, s.Source)) steps.Add(RestoreStep(s.TrashPath!, s.Source, s.Size)); else lost++;
                    break;
                case StepKind.Copy:
                case StepKind.Move:
                    bool later = willExist.Remove(s.Dest!);
                    var now = later ? new FileRecord { Path = s.Dest!, Size = s.Size, ModifiedUtc = s.ModifiedUtc } : Scanner.Describe(s.Dest!);
                    bool kept = s.Detail is not null && s.Kind == StepKind.Move; // the original was never removed
                    if (now is null || now.Size != s.Size || rules.IsProtected(s.Dest!) || (s.Kind == StepKind.Move && rules.IsProtected(s.Source))) lost++;
                    else if (s.Kind == StepKind.Copy || kept) steps.Add(new Step { Kind = StepKind.Delete, Source = s.Dest!, Size = now.Size, ModifiedUtc = now.ModifiedUtc });
                    else
                    {
                        steps.Add(new Step { Kind = StepKind.Move, Source = s.Dest!, Dest = s.Source, Size = now.Size, ModifiedUtc = now.ModifiedUtc });
                        willExist.Add(s.Source);
                    }
                    if (s.Overwrite && s.TrashPath is not null)
                    {
                        if (Restorable(s.TrashPath, null)) steps.Add(RestoreStep(s.TrashPath, s.Dest!, 0)); else lost++;
                    }
                    break;
            }
        }
        // Folders come back before the files that go in them.
        var ordered = steps.Where(s => s.Kind == StepKind.CreateFolder).OrderBy(s => s.Source.Length)
            .Concat(steps.Where(s => s.Kind is not (StepKind.CreateFolder or StepKind.RemoveFolder)))
            .Concat(steps.Where(s => s.Kind == StepKind.RemoveFolder).OrderByDescending(s => s.Source.Length)).ToList();
        if (lost > 0) notes.Add($"{lost} change(s) can no longer be undone, because the file was changed, moved or protected, or because its undo data was cleared or the Recycle Bin emptied.");
        return new OperationPlan
        {
            Kind = OperationKind.Undo, Title = "Undo: " + entry.Title, Verb = "Undo", Rules = rules,
            FixedSteps = ordered, UndoesOperation = entry.Id, Notes = notes, Trash = trash
        }.Recalculate();

        static bool Restorable(string? trashPath, string? original) =>
            trashPath is not null && File.Exists(trashPath) && (original is null || !File.Exists(original));
        static Step RestoreStep(string trashPath, string dest, long size) =>
            new() { Kind = StepKind.Restore, Source = trashPath, TrashPath = trashPath, Dest = dest, Size = size };
    }
}
