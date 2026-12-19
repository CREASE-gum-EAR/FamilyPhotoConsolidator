using PhotoConsolidator.Core;
using Xunit;

namespace PhotoConsolidator.Tests;

public class OperationTests : Fixture
{
    static readonly DateTime T = new(2019, 7, 4, 15, 30, 0);

    [Fact]
    public void Dry_run_changes_nothing()
    {
        Photo(@"src\a.jpg", 1, T); Text(@"src\sub\b.txt", "x"); Photo(@"dst\old.jpg", 2, T);
        var before = (Snapshot(P("src")), Snapshot(P("dst")));
        Planner.Transfer([P("src")], P("dst"), true, Rules);
        Planner.Sort([P("src")], null, new([SortKey.Year]), true, Rules);
        Planner.Delete([P("src")], Rules);
        Assert.Equal(before.Item1, Snapshot(P("src"))); Assert.Equal(before.Item2, Snapshot(P("dst")));
        Assert.Equal(3, Directory.EnumerateFileSystemEntries(P("src"), "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public void Result_matches_the_preview()
    {
        Photo(@"src\a.jpg", 1, T); Photo(@"src\sub\b.jpg", 2, T); Dir("src", "empty"); Text(@"dst\src\a.jpg", "different");
        var plan = Planner.Transfer([P("src")], P("dst"), false, Rules);
        var expected = plan.Items.Select(i => i.Final!).Append(P(@"dst\src\a.jpg")).Order().ToList();
        var r = Run(plan);
        Assert.All(r.Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.Equal(expected, Directory.EnumerateFiles(P("dst"), "*", SearchOption.AllDirectories).Order());
        Assert.True(Directory.Exists(P(@"dst\src\empty")));
        Assert.Equal("different", File.ReadAllText(P(@"dst\src\a.jpg")));
        Assert.True(File.Exists(P(@"dst\src\a_2.jpg")));
    }

    [Fact]
    public void Copy_keeps_content_and_times()
    {
        var a = Photo(@"src\a.jpg", 1, T);
        File.SetLastWriteTimeUtc(a, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        Run(Planner.Transfer([a], Dir("dst"), false, Rules));
        Assert.Equal(Hashing.Sha256(a), Hashing.Sha256(P(@"dst\a.jpg")));
        Assert.Equal(File.GetLastWriteTimeUtc(a), File.GetLastWriteTimeUtc(P(@"dst\a.jpg")));
    }

    [Fact]
    public void Changed_file_is_skipped()
    {
        var a = Text(@"src\a.txt", "one"); Text(@"src\b.txt", "two");
        var c = Planner.Transfer([a, P(@"src\b.txt")], Dir("dst"), true, Rules).Confirm();
        File.WriteAllText(a, "changed since");
        var r = Executor.Run(c);
        Assert.Equal(1, r.Count(StepStatus.Skipped));
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(P(@"dst\a.txt")));
        Assert.True(File.Exists(P(@"dst\b.txt")));
    }

    [Fact]
    public void Confirmation_works_once_and_not_while_blocked()
    {
        Text(@"src\a.txt", "one");
        var c = Planner.Transfer([P(@"src\a.txt")], Dir("dst"), false, Rules).Confirm();
        Executor.Run(c);
        Assert.Throws<InvalidOperationException>(() => Executor.Run(c));
        Assert.Throws<InvalidOperationException>(() => Planner.Transfer([P("nothing.txt")], P("dst"), false, Rules).Confirm());
    }

    [Fact]
    public void Duplicates_must_be_decided_and_can_be_left_moved_or_mixed()
    {
        var a = Photo(@"src\a.jpg", 1, T); var b = Photo(@"src\b.jpg", 2, T.AddHours(1)); var c = Photo(@"src\c.jpg", 3, T.AddHours(2));
        Directory.CreateDirectory(P(@"lib\Aunt Sue\Wedding")); File.Copy(a, P(@"lib\Aunt Sue\Wedding\x.jpg")); File.Copy(b, P(@"lib\Aunt Sue\Wedding\y.jpg"));
        Dir("lib", "Aunt Sue");
        Catalog.SetMark(P("lib"), FolderMark.Collection, true);

        var plan = Planner.Transfer([a, b, c], P(@"lib\Aunt Sue"), true, Rules);
        Assert.Equal(2, plan.Count(Outcome.Undecided));
        Assert.False(plan.CanConfirm);
        Assert.Throws<InvalidOperationException>(() => plan.Confirm());

        plan.Choices[MatchGroup.Exact] = GroupChoice.Proceed;
        Assert.Equal(3, plan.Recalculate().Count(Outcome.Proceed));

        plan.Choices[MatchGroup.Exact] = GroupChoice.Custom;
        Assert.False(plan.Recalculate().CanConfirm);
        plan.Items[0].Choice = ItemChoice.Proceed; plan.Items[1].Choice = ItemChoice.LeaveBehind;
        Run(plan.Recalculate());
        Assert.False(File.Exists(a)); Assert.True(File.Exists(b)); Assert.False(File.Exists(c));
        Assert.True(File.Exists(P(@"lib\Aunt Sue\a.jpg"))); Assert.False(File.Exists(P(@"lib\Aunt Sue\b.jpg")));
    }

    [Fact]
    public void Copy_looks_for_duplicates_only_in_the_target_folder_and_its_subfolders()
    {
        Photo(@"src\a.jpg", 1, T); Photo(@"src\b.jpg", 2, T);
        Dir("lib", "other"); File.Copy(P(@"src\a.jpg"), P(@"lib\other\a.jpg"));
        Dir("lib", @"in\deep"); File.Copy(P(@"src\b.jpg"), P(@"lib\in\deep\b.jpg"));
        Catalog.SetMark(P("lib"), FolderMark.Collection, true);
        var plan = Planner.Transfer([P(@"src\a.jpg"), P(@"src\b.jpg")], P(@"lib\in"), false, Rules);
        // The copy elsewhere in the collection is not looked for; the one under the target folder is.
        Assert.Null(plan.Items.Single(i => i.Source.Name == "a.jpg").Match);
        Assert.Equal(MatchLevel.Exact, plan.Items.Single(i => i.Source.Name == "b.jpg").Match!.Level);
    }

    [Fact]
    public void Copying_twice_and_leaving_matches_behind_copies_nothing_even_after_rearranging()
    {
        Photo(@"src\a.jpg", 1, T); Photo(@"src\b.jpg", 2, T); Dir("lib");
        Run(Planner.Transfer([P(@"src\a.jpg"), P(@"src\b.jpg")], P("lib"), false, Rules));
        Dir("lib", "moved"); File.Move(P(@"lib\a.jpg"), P(@"lib\moved\renamed.jpg"));
        var again = LeaveMatches(Planner.Transfer([P(@"src\a.jpg"), P(@"src\b.jpg")], P("lib"), false, Rules));
        Assert.Equal(0, again.Count(Outcome.Proceed));
        Assert.Empty(again.Steps);
    }

    [Fact]
    public void Corrupted_copy_is_discarded_and_original_kept()
    {
        var a = Text(@"src\a.txt", "precious");
        Executor.AfterCopyWritten = p => File.AppendAllText(p, "!");
        var r = Run(Planner.Transfer([a], Dir("dst"), false, Rules));
        Assert.Equal(1, r.Count(StepStatus.Failed));
        Assert.Empty(Directory.GetFiles(P("dst")));
        Assert.Equal("precious", File.ReadAllText(a));
    }

    [Fact]
    public void Protected_folder_is_never_changed()
    {
        Photo(@"safe\a.jpg", 1, T); Text(@"src\b.txt", "b"); Dir("dst");
        Catalog.SetMark(P("safe"), FolderMark.Protected, true);
        var before = Snapshot(P("safe"));
        OperationPlan[] plans =
        [
            Planner.Transfer([P(@"safe\a.jpg")], P("dst"), true, Rules), Planner.Delete([P(@"safe\a.jpg")], Rules),
            Planner.Rename([P(@"safe\a.jpg")], new("z"), Rules), Planner.Sort([P(@"safe\a.jpg")], null, new([SortKey.Year]), true, Rules),
            Planner.Transfer([P(@"src\b.txt")], P("safe"), false, Rules)
        ];
        Assert.All(plans, p => Assert.False(p.CanConfirm));
        Assert.Throws<InvalidOperationException>(() => Planner.NewFolder(P("safe"), "x", Rules));
        Assert.Equal(1, Run(Planner.Transfer([P(@"safe\a.jpg")], P("dst"), false, Rules)).Count(StepStatus.Done));
        Assert.Equal(before, Snapshot(P("safe")));
    }

    [Fact]
    public void Collection_accepts_additions_but_changes_need_the_second_warning()
    {
        Photo(@"lib\a.jpg", 1, T); Text(@"src\b.txt", "b"); Dir("dst");
        Catalog.SetMark(P("lib"), FolderMark.Collection, true);
        Assert.True(Planner.Transfer([P(@"src\b.txt")], P("lib"), false, Rules).CanConfirm);
        OperationPlan[] changes =
        [
            Planner.Transfer([P(@"lib\a.jpg")], P("dst"), true, Rules), Planner.Delete([P(@"lib\a.jpg")], Rules),
            Planner.Rename([P(@"lib\a.jpg")], new("z"), Rules), Planner.Sort([P(@"lib\a.jpg")], null, new([SortKey.Year]), true, Rules)
        ];
        Assert.All(changes, p => { Assert.False(p.CanConfirm); Assert.Single(p.CollectionChanges); p.CollectionWarningWaived = true; Assert.True(p.Recalculate().CanConfirm); });
    }

    [Fact]
    public void Undo_of_an_addition_to_a_collection_needs_the_second_warning()
    {
        Text(@"src\b.txt", "b"); Dir("lib"); Catalog.SetMark(P("lib"), FolderMark.Collection, true);
        Run(Planner.Transfer([P(@"src\b.txt")], P("lib"), false, Rules));
        var undo = Executor.PlanUndo(Executor.NextToUndo()!, Rules);
        Assert.False(undo.CanConfirm);
        undo.CollectionWarningWaived = true;
        Run(undo.Recalculate());
        Assert.Empty(Directory.GetFiles(P("lib")));
    }

    [Fact]
    public void Undo_restores_move_sort_rename_and_delete()
    {
        for (int i = 0; i < 4; i++) Photo($@"src\deep\p{i}.jpg", i + 1, T.AddMonths(i * 7));
        Dir("dst");
        var before = Snapshot(P("src"));
        Func<OperationPlan>[] ops =
        [
            () => Planner.Transfer([P("src")], P("dst"), true, Rules),
            () => Planner.Sort([P("src")], null, new([SortKey.Year, SortKey.Month]), true, Rules),
            () => Planner.Rename([P(@"src\deep\p0.jpg"), P(@"src\deep\p1.jpg")], new("{date}_{n}"), Rules),
            () => Planner.Delete([P("src")], Rules),
            () => Planner.Flatten([P("src")], null, true, Rules)
        ];
        foreach (var op in ops)
        {
            var r = Run(op());
            Assert.True(r.Count(StepStatus.Done) >= 2);
            Assert.NotEqual(before, Directory.Exists(P("src")) ? Snapshot(P("src")) : []);
            Run(Executor.PlanUndo(Executor.NextToUndo()!, Rules));
            Assert.Equal(before, Snapshot(P("src")));
            Assert.Null(Executor.NextToUndo());
            Assert.Empty(Directory.EnumerateFileSystemEntries(P("dst")));
        }
    }

    [Fact]
    public void Overwrite_is_only_by_choice_and_can_be_undone()
    {
        var a = Text(@"src\a.txt", "new"); var old = Text(@"dst\a.txt", "old one");
        var plan = Planner.Transfer([a], P("dst"), true, Rules);
        Assert.Equal(P(@"dst\a_2.txt"), plan.Items[0].Final);
        plan.NameChoice = NameChoice.Overwrite;
        Run(plan.Recalculate());
        Assert.Equal("new", File.ReadAllText(old));
        Run(Executor.PlanUndo(Executor.NextToUndo()!, Rules));
        Assert.Equal("old one", File.ReadAllText(old));
        Assert.Equal("new", File.ReadAllText(a));
    }

    [Fact]
    public void Better_copy_can_replace_the_one_in_the_collection()
    {
        var good = Photo(@"src\IMG_1.jpg", 5, T);
        var poor = Compress(good, @"lib\in\2019\IMG_1.jpg", 800, 70, true);
        Catalog.SetMark(P("lib"), FolderMark.Collection, true);
        Dir("lib", "in");
        var plan = Planner.Transfer([good], P(@"lib\in"), false, Rules);
        Assert.Equal(MatchGroup.BetterCopy, plan.Items[0].Group);
        plan.Choices[MatchGroup.BetterCopy] = GroupChoice.Custom;
        plan.Items[0].Choice = ItemChoice.Replace;
        Assert.False(plan.Recalculate().CanConfirm);
        plan.CollectionWarningWaived = true;
        Run(plan.Recalculate());
        Assert.Equal(Hashing.Sha256(good), Hashing.Sha256(poor));
        Assert.Equal(1, Trash.Count);
    }

    [Fact]
    public void Names_can_be_swapped_within_a_batch_and_undone()
    {
        Photo(@"src\002.jpg", 1, T); Photo(@"src\001.jpg", 2, T.AddHours(1));
        var before = Snapshot(P("src"));
        var first = Hashing.Sha256(P(@"src\002.jpg"));
        Run(Planner.Rename([P(@"src\001.jpg"), P(@"src\002.jpg")], new("{n}"), Rules));
        Assert.Equal(first, Hashing.Sha256(P(@"src\001.jpg")));
        Assert.Equal(2, Directory.GetFiles(P("src")).Length);
        Run(Executor.PlanUndo(Executor.NextToUndo()!, Rules));
        Assert.Equal(before, Snapshot(P("src")));
    }

    [Fact]
    public void Letter_case_can_be_changed()
    {
        Text(@"src\IMG_A.TXT", "x");
        Run(Planner.Rename([P(@"src\IMG_A.TXT")], new("{name}") { Case = LetterCase.Lower }, Rules));
        Assert.Equal("img_a.TXT", Path.GetFileName(Directory.GetFiles(P("src"))[0]));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void Killed_operation_can_be_resumed(int at)
    {
        for (int i = 0; i < 4; i++) Text($@"src\f{i}.txt", "content " + i);
        var before = Snapshot(P("src"));
        var plan = Planner.Transfer(Enumerable.Range(0, 4).Select(i => P($@"src\f{i}.txt")), Dir("dst"), true, Rules);
        int n = 0;
        Executor.BeforeStep = s => { if (n++ == at) throw new SimulatedCrash(); };
        Assert.Throws<SimulatedCrash>(() => Run(plan));
        var fresh = new Executor(Catalog, Trash);
        var op = Assert.Single(fresh.Interrupted());
        fresh.Resume(op.Id);
        Assert.Equal(before, Snapshot(P("dst")));
        Assert.Empty(Directory.GetFiles(P("src")));
        Run(fresh.PlanUndo(fresh.NextToUndo()!, Rules));
        Assert.Equal(before, Snapshot(P("src")));
    }

    [Fact]
    public void Crash_after_copying_but_before_verifying_loses_nothing()
    {
        var a = Text(@"src\a.txt", "data"); Dir("dst");
        Executor.AfterCopyWritten = _ => throw new SimulatedCrash();
        Assert.Throws<SimulatedCrash>(() => Run(Planner.Transfer([a], P("dst"), false, Rules)));
        Assert.False(File.Exists(P(@"dst\a.txt")));
        var fresh = new Executor(Catalog, Trash);
        Assert.Equal(1, fresh.Resume(fresh.Interrupted()[0].Id).Count(StepStatus.Done));
        Assert.Equal([P(@"dst\a.txt")], Directory.GetFiles(P("dst")));
    }

    [Fact]
    public void Cancelled_operation_can_be_stopped_and_undone()
    {
        for (int i = 0; i < 4; i++) Text($@"src\f{i}.txt", "content " + i);
        var before = Snapshot(P("src"));
        using var cts = new CancellationTokenSource();
        int n = 0;
        Executor.BeforeStep = _ => { if (++n == 2) cts.Cancel(); };
        var r = Executor.Run(Planner.Transfer(Enumerable.Range(0, 4).Select(i => P($@"src\f{i}.txt")), Dir("dst"), true, Rules).Confirm(), null, cts.Token);
        Assert.Equal("cancelled", r.Status);
        Executor.Abandon(r.Id);
        Run(Executor.PlanUndo(Executor.NextToUndo()!, Rules));
        Assert.Equal(before, Snapshot(P("src")));
    }

    [Fact]
    public void Related_files_stay_together_and_share_a_name()
    {
        Photo(@"src\IMG_1.jpg", 1, T); Text(@"src\IMG_1.cr2", "raw"); Text(@"src\IMG_1.xmp", "<x/>"); Text(@"src\IMG_2.jpg.json", "{}");
        Text(@"dst\IMG_1.jpg", "someone else");
        Run(Planner.Transfer([P(@"src\IMG_1.jpg")], P("dst"), true, Rules));
        Assert.Equal(["IMG_1.jpg", "IMG_1_2.cr2", "IMG_1_2.jpg", "IMG_1_2.xmp"], Directory.GetFiles(P("dst")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["IMG_2.jpg.json"], Directory.GetFiles(P("src")).Select(Path.GetFileName));
    }

    [Fact]
    public void Deleting_a_jpeg_never_takes_its_raw()
    {
        Photo(@"src\IMG_1.jpg", 1, T); Text(@"src\IMG_1.cr2", "raw"); Text(@"src\IMG_1.xmp", "<x/>");
        Run(Planner.Delete([P(@"src\IMG_1.jpg")], Rules));
        Assert.Equal(["IMG_1.cr2", "IMG_1.xmp"], Directory.GetFiles(P("src")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Sort_puts_every_file_in_one_folder_and_never_guesses()
    {
        Photo(@"src\a.jpg", 1, new(2018, 3, 1, 10, 0, 0)); Photo(@"src\b.jpg", 2, new(2019, 8, 1, 10, 0, 0), "Other Cam"); Photo(@"src\c.jpg", 3, null, null); Text(@"other\keep.txt", "x");
        var plan = Planner.Sort([P("src")], null, new([SortKey.Year, SortKey.Camera]), true, Rules);
        Run(plan);
        Assert.Equal([@"2018\TestCam X1\a.jpg", @"2019\Other Cam\b.jpg", @"No date\No camera\c.jpg"], Snapshot(P("src")).Keys.Order());
        Assert.True(File.Exists(P(@"other\keep.txt")));
        Assert.DoesNotContain(Planner.Sort([P("src")], null, new([SortKey.Year, SortKey.Camera]), true, Rules).Steps, s => s.Kind == StepKind.Move);
    }

    [Fact]
    public void Approximate_date_is_not_sorted_finer_than_known()
    {
        Photo(@"src\a.jpg", 1, new(1975, 7, 1));
        Text(@"src\a.jpg.xmp", """<x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:dc="http://purl.org/dc/elements/1.1/"><rdf:RDF><rdf:Description><dc:subject><rdf:Bag><rdf:li>approximate date: year</rdf:li></rdf:Bag></dc:subject></rdf:Description></rdf:RDF></x:xmpmeta>""");
        var plan = Planner.Sort([P(@"src\a.jpg")], null, new([SortKey.Year, SortKey.Month]), true, Rules);
        Assert.Equal(P(@"src\1975\Unknown month\a.jpg"), plan.Items.First(i => !i.IsSidecar).Final);
    }

    [Fact]
    public void Flatten_resolves_equal_names()
    {
        Text(@"src\a\x.txt", "1"); Text(@"src\b\x.txt", "2");
        Run(Planner.Flatten([P("src")], null, true, Rules));
        Assert.Equal(["x.txt", "x_2.txt"], Directory.EnumerateFileSystemEntries(P("src")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Folder_cannot_go_inside_itself_and_marked_folder_cannot_be_moved()
    {
        Text(@"src\a.txt", "1"); Dir("src", "in"); Dir("dst");
        Assert.Throws<InvalidOperationException>(() => Planner.Transfer([P("src")], P(@"src\in"), false, Rules));
        Catalog.SetMark(P("src"), FolderMark.Collection, true);
        Assert.Throws<InvalidOperationException>(() => Planner.Transfer([P("src")], P("dst"), true, Rules));
        Assert.Throws<InvalidOperationException>(() => Catalog.SetMark(P(@"src\in"), FolderMark.Collection, true));
    }

    [Fact]
    public void Long_paths_work()
    {
        var deep = string.Join('\\', Enumerable.Repeat("a folder with a rather long name", 8));
        Text($@"src\{deep}\f.txt", "x"); Dir("dst");
        Assert.True(P("src", deep).Length > 260);
        Run(Planner.Transfer([P("src")], P("dst"), true, Rules));
        Assert.True(File.Exists(P("dst", "src", deep, "f.txt")));
        Assert.False(Directory.Exists(P("src")));
    }

    [Fact]
    public void Holding_folder_keeps_structure_and_restores()
    {
        var f = Text(@"vol\x\y\a.txt", "1");
        var held = Core.Trash.Hold(f, P("hold"));
        Assert.EndsWith(@"vol\x\y\a.txt", held);
        new Trash().Restore(held, f);
        Assert.Equal("1", File.ReadAllText(f));
    }

    [Fact]
    public void Real_recycle_bin_round_trip()
    {
        var f = Text("recycle-me.txt", "hello");
        var t = new Trash();
        var where = t.Delete(f);
        Assert.False(File.Exists(f));
        t.Restore(where, f);
        Assert.Equal("hello", File.ReadAllText(f));
        Assert.False(File.Exists(where));
    }

    sealed class SimulatedCrash : Exception;
}
