using PhotoConsolidator.Core;
using Xunit;

namespace PhotoConsolidator.Tests;

/// <summary>Clearing what is kept for Undo, with holding folders inside the throwaway test folder.</summary>
public sealed class UndoStoreTests : Fixture
{
    string Holding(string drive) => P(drive, PathRules.HoldingFolderName);

    void EditTitle(string file) =>
        Assert.All(Run(Planner.Edit([file], new() { Values = new() { [TagField.Title] = "New title" }, ReplaceExisting = true }, Rules)).Steps, s => Assert.Equal(StepStatus.Done, s.Status));

    [Fact]
    public void Lists_each_location_with_its_own_size()
    {
        Text(@"state\Undo\1-0.bin", "12345");
        Text(@"state\Undo\notes.txt", "not ours");
        Text($@"e\{PathRules.HoldingFolderName}\Trip\a.jpg", "123");
        Text($@"e\{PathRules.HoldingFolderName}\b.jpg", "1234");
        Dir("f");

        var all = UndoStore.Measure(Catalog.UndoFolder, [Holding("e"), Holding("e").ToUpperInvariant(), Holding("f")]);

        Assert.Equal([(Catalog.UndoFolder, false, 1, 5L), (Holding("e"), true, 2, 7L)], all.Found.Select(l => (l.Folder, l.IsHolding, l.Files.Count, l.Size)));
        Assert.Equal(12, all.Size);
        Assert.Empty(all.Offline);
    }

    [Fact]
    public void Clears_only_the_chosen_location_and_only_what_was_shown()
    {
        var kept = Text(@"state\Undo\1-0.bin", "12345");
        var readOnly = Text($@"e\{PathRules.HoldingFolderName}\Trip\a.jpg", "123");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var photo = Text(@"e\Trip\photo.jpg", "a photo that was not deleted");
        var holding = UndoStore.Measure(Catalog.UndoFolder, [Holding("e")]).Found.Single(l => l.IsHolding);
        var later = Text($@"e\{PathRules.HoldingFolderName}\later.jpg", "deleted after the list was shown");

        var r = UndoStore.Clear([holding]);

        Assert.Equal((1, 3L, 0, false), (r.Files, r.Bytes, r.Failed, r.Cancelled));
        Assert.False(File.Exists(readOnly));
        Assert.False(Directory.Exists(Path.GetDirectoryName(readOnly)));
        Assert.All([kept, photo, later], f => Assert.True(File.Exists(f)));

        UndoStore.Clear(UndoStore.Measure(Catalog.UndoFolder, [Holding("e")]).Found);
        Assert.False(Directory.Exists(Holding("e")));
        Assert.True(File.Exists(photo));
    }

    [Fact]
    public void A_locked_file_is_reported_and_the_rest_is_cleared()
    {
        var locked = Text(@"state\Undo\1-0.bin", "12345");
        Text(@"state\Undo\1-1.bin", "123");
        var all = UndoStore.Measure(Catalog.UndoFolder, []);
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var r = UndoStore.Clear(all.Found);
            Assert.Equal((1, 3L, 1), (r.Files, r.Bytes, r.Failed));
            Assert.NotNull(r.Problem);
        }
        Assert.Equal([locked], Directory.GetFiles(Catalog.UndoFolder));
    }

    [Fact]
    public void The_log_tells_which_shares_have_a_holding_folder()
    {
        var step = new Step { Kind = StepKind.Delete, Source = @"\\server\share\Trip\a.jpg", TrashPath = $@"\\server\share\{PathRules.HoldingFolderName}\Trip\a.jpg" };
        var recycled = new Step { Seq = 1, Kind = StepKind.Delete, Source = @"C:\b.jpg", TrashPath = @"C:\$Recycle.Bin\S-1\$R1.jpg" };
        Catalog.BeginOperation("Delete", [step, recycled], null);
        Assert.Equal([$@"\\server\share\{PathRules.HoldingFolderName}"], Catalog.HoldingFolders());
    }

    [Fact]
    public void After_clearing_edits_older_operations_can_still_be_undone()
    {
        var moved = Text(@"a\b.txt", "b");
        var photo = Photo(@"a\p.jpg", 1);
        Dir("t");
        Run(Planner.Transfer([moved], P("t"), true, Rules));
        EditTitle(photo);
        var edited = Hashing.Sha256(photo);

        UndoStore.Clear(UndoStore.Measure(Catalog.UndoFolder, []).Found);
        var plan = Executor.PlanNextUndo(Rules)!;

        Assert.Equal(StepKind.Move, plan.Steps.Single(s => s.Kind != StepKind.RemoveFolder).Kind);
        Assert.Contains(plan.Warnings, w => w.Contains("passed over"));
        Run(plan);
        Assert.True(File.Exists(moved));
        Assert.Equal(edited, Hashing.Sha256(photo)); // clearing and undoing leave the edited photo as it is

        Assert.False(Executor.PlanNextUndo(Rules)!.CanConfirm); // only the cleared edit is left
    }

    [Fact]
    public void The_newest_operation_is_undone_first_while_its_data_is_there()
    {
        var photo = Photo(@"a\p.jpg", 1);
        var before = Hashing.Sha256(photo);
        Run(Planner.Transfer([Text(@"a\b.txt", "b")], Dir("t"), true, Rules));
        EditTitle(photo);
        var plan = Executor.PlanNextUndo(Rules)!;
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("passed over"));
        Run(plan);
        Assert.Equal(before, Hashing.Sha256(photo));
    }
}
