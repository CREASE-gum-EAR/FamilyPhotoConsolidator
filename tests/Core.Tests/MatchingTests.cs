using PhotoConsolidator.Core;
using Xunit;
using Xunit.Abstractions;

namespace PhotoConsolidator.Tests;

public class MatchingTests(ITestOutputHelper log) : Fixture
{
    static readonly DateTime T = new(2019, 7, 4, 15, 30, 12);

    Dictionary<string, MatchResult> Match(string src, string lib) =>
        new Matcher(Indexer).Match(Scanner.Files(P(src), true).ToList(), Scanner.Files(P(lib), true).ToList());

    [Fact]
    public void Edited_tags_still_match()
    {
        // Same pixels and settings, so the picture data is identical and only the tags differ.
        var a = Photo(@"src\a.jpg", 1, T); var b = Photo(@"lib\b.jpg", 1, T.AddDays(3), "Corrected");
        Assert.NotEqual(Hashing.Sha256(a), Hashing.Sha256(b));
        Assert.Equal(MatchLevel.SameDifferentTags, Match("src", "lib")[a].Level);
    }

    [Fact]
    public void Collection_check_goes_as_deep_as_chosen()
    {
        foreach (var d in new[] { "x", "y", "z", "w" }) Directory.CreateDirectory(P($@"lib\{d}"));
        var a = Photo(@"lib\x\a.jpg", 1, T);
        File.Copy(a, P(@"lib\y\a copy.jpg"));
        var b = Photo(@"lib\y\b.jpg", 1, T.AddDays(3), "Corrected");
        var c = Photo(@"lib\z\c.jpg", 2, T.AddYears(-5));
        Compress(a, @"lib\z\small.jpg", 700, 70, true);
        // Same size, same first and last 64 KB, different in the middle: not identical.
        var bytes = new byte[400_000];
        new Random(7).NextBytes(bytes);
        File.WriteAllBytes(P(@"lib\w\m1.jpg"), bytes);
        bytes[200_000] ^= 1;
        File.WriteAllBytes(P(@"lib\w\m2.jpg"), bytes);
        Assert.Equal(Hashing.Quick(P(@"lib\w\m1.jpg")), Hashing.Quick(P(@"lib\w\m2.jpg")));

        Assert.Equal(Hashing.PictureLength(a), Hashing.PictureLength(b));
        Assert.NotEqual(Hashing.PictureLength(a), Hashing.PictureLength(c));
        Assert.Equal(Hashing.Picture(a).Length, Hashing.PictureLength(a));

        List<DuplicateGroup> Groups(CheckDepth d) => new DuplicateAlerts(Indexer).Check(P("lib"), d).Alerts.Select(x => x.Group).ToList();
        var identical = Assert.Single(Groups(CheckDepth.Identical));
        Assert.Equal(MatchLevel.Exact, identical.Level);
        Assert.Equal(2, identical.Files.Count);
        var same = Assert.Single(Groups(CheckDepth.SamePicture));
        Assert.Equal(3, same.Files.Count);
        Assert.Equal(MatchLevel.SameDifferentTags, same.Level);
        var visual = Assert.Single(Groups(CheckDepth.Visual));
        Assert.Contains(visual.Files, f => f.Name == "small.jpg");
        Assert.DoesNotContain(visual.Files, f => f.Name is "c.jpg" or "m1.jpg" or "m2.jpg");

        // Picture lengths are remembered, so the next check reads only the headers it has not seen.
        var again = Scanner.Describe(b)!;
        Catalog.Load(again);
        Assert.Equal(Hashing.PictureLength(b), again.PictureLength);
    }

    [Fact]
    public void Photos_hashed_before_lengths_were_kept_are_not_opened_again_for_a_few_new_ones()
    {
        var a = Photo(@"lib\a.jpg", 1, T);
        var b = Photo(@"lib\b.jpg", 1, T.AddDays(3), "Corrected");
        var known = Scanner.Describe(a)!;
        known.ImageHash = Hashing.ImageData(a);
        var added = Scanner.Describe(b)!;
        Indexer.LoadImageHashesWhereLengthsMeet([known, added]);
        Assert.Equal(known.ImageHash, added.ImageHash);
        Assert.Null(known.PictureLength); // not measured
    }

    [Fact]
    public void Automatic_check_finds_copies_in_a_listed_collection_and_leaves_out_ignored_ones()
    {
        foreach (var d in new[] { "x", "y" }) Directory.CreateDirectory(P($@"lib\{d}"));
        var a = Photo(@"lib\x\a.jpg", 1, T);
        File.Copy(a, P(@"lib\y\a.jpg"));
        Photo(@"lib\y\b.jpg", 1, T.AddDays(3), "Corrected");
        Compress(Photo(@"lib\x\c.jpg", 2, T), @"lib\y\small c.jpg", 700, 70, true);
        var alerts = new DuplicateAlerts(Indexer);
        var listed = Scanner.Files(P("lib"), true).ToList();
        var found = Assert.Single(alerts.Find(P("lib"), listed, CheckDepth.SamePicture));
        Assert.Equal(3, found.Group.Files.Count); // the compressed copy is left to the Advanced check
        alerts.Ignore(found.Group);
        Assert.Empty(alerts.Find(P("lib"), Scanner.Files(P("lib"), true).ToList(), CheckDepth.SamePicture));
    }

    [Fact]
    public void Duplicate_groups_are_listed_in_the_order_chosen()
    {
        foreach (var d in new[] { "a", "b" }) Directory.CreateDirectory(P($@"lib\{d}"));
        var old = Photo(@"lib\a\zebra.jpg", 1, T.AddYears(-10), width: 640, height: 480);
        File.Copy(old, P(@"lib\b\zebra.jpg"));
        var big = Photo(@"lib\b\apple.jpg", 2, T);
        File.Copy(big, P(@"lib\a\apple.jpg"));
        var groups = new DuplicateAlerts(Indexer).Check(P("lib"), CheckDepth.Identical).Alerts.Select(x => x.Group).ToList();
        string First(DuplicateOrder o) => DuplicateFinder.Order(groups, o)[0].Files[0].Name;
        Assert.Equal("apple.jpg", First(DuplicateOrder.BigToSmall));
        Assert.Equal("zebra.jpg", First(DuplicateOrder.SmallToBig));
        Assert.Equal("apple.jpg", First(DuplicateOrder.FileName));
        Assert.Equal("zebra.jpg", First(DuplicateOrder.OldToNew));
        Assert.Equal("apple.jpg", First(DuplicateOrder.NewToOld));
        Assert.Equal(@"lib\a", Path.GetRelativePath(P(""), DuplicateFinder.Order(groups, DuplicateOrder.FolderPath)[0].Files[0].Folder));
    }

    [Theory]
    [InlineData(1200, 85, true)] [InlineData(1200, 60, true)] [InlineData(700, 70, true)] [InlineData(1600, 75, true)]
    [InlineData(1200, 85, false)] [InlineData(1200, 60, false)] [InlineData(700, 70, false)] [InlineData(1600, 75, false)]
    public void Compressed_copies_are_found(int width, int quality, bool metadata)
    {
        for (int s = 1; s <= 8; s++)
        {
            var o = Photo($@"lib\IMG_{s}.jpg", s, T.AddMinutes(s * 7));
            Compress(o, $@"src\{(metadata ? "IMG" : "whatsapp")}_{s}.jpg", width, quality, metadata);
        }
        var m = Match("src", "lib");
        foreach (var f in Directory.GetFiles(P("src")))
        {
            Assert.True(m.TryGetValue(f, out var r), "No match for " + f);
            log.WriteLine($"{Path.GetFileName(f)} -> {Path.GetFileName(r!.Existing.Path)} {r.Level} {r.Evidence}");
            Assert.Equal(MatchLevel.CompressedCopy, r.Level);
            Assert.Equal(f.Split('_')[^1], r.Existing.Path.Split('_')[^1]);
            Assert.Equal(MatchQuality.ExistingIsBetter, r.Quality);
        }
    }

    [Fact]
    public void Burst_frames_match_their_own_original()
    {
        for (int s = 1; s <= 4; s++)
            for (int shot = 0; shot < 4; shot++)
                Compress(Photo($@"lib\DSC_{s}{shot}.jpg", s, T.AddMinutes(s), shot: shot), $@"src\google_{s}{shot}.jpg", 1000, 75, true);
        var m = Match("src", "lib");
        foreach (var f in Directory.GetFiles(P("src")))
        {
            log.WriteLine($"{Path.GetFileName(f)} -> {Path.GetFileName(m[f].Existing.Path)} {m[f].Level} {m[f].Evidence}");
            Assert.Equal(f.Split('_')[^1], m[f].Existing.Path.Split('_')[^1]);
            Assert.Equal(MatchLevel.CompressedCopy, m[f].Level);
        }
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void Burst_frame_without_its_original_is_not_matched_to_a_neighbor(bool metadata)
    {
        for (int s = 1; s <= 8; s++)
        {
            Photo($@"lib\DSC_{s}.jpg", s, T.AddMinutes(s), shot: 0);
            Compress(Photo($@"tmp\n_{s}.jpg", s, T.AddMinutes(s), shot: 1), $@"src\google_{s}.jpg", 1000, 75, metadata);
        }
        var m = Match("src", "lib");
        foreach (var (f, r) in m) log.WriteLine($"{Path.GetFileName(f)} {r.Level} {r.Evidence}");
        Assert.DoesNotContain(m.Values, r => r.Level >= MatchLevel.CompressedCopy);
    }

    [Fact]
    public void Different_pictures_are_never_matched()
    {
        for (int s = 1; s <= 30; s++) { Photo($@"lib\IMG_{s}.jpg", s, T); Photo($@"src\IMG_{s}.jpg", s + 100, T, width: 1200, height: 900, quality: 80); }
        Assert.Empty(Match("src", "lib"));
    }

    [Fact]
    public void Black_and_white_version_is_only_a_possible_match()
    {
        Photo(@"lib\IMG_1.jpg", 3, T); var g = Photo(@"src\IMG_1.jpg", 3, T, gray: true, width: 1200, height: 900);
        Assert.Equal(MatchLevel.Possible, Match("src", "lib")[g].Level);
    }

    /// <summary>A faded scan and its restored version: other colors, more contrast, a little cut off the edges.</summary>
    string Restore(string source, string relative, double crop = 0.03, int width = 1800)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var src = Imaging.Load(source, 4096, 1)!;
        int x = (int)(src.PixelWidth * crop), y = (int)(src.PixelHeight * crop), w = src.PixelWidth - 2 * x, h = src.PixelHeight - y;
        var cut = new System.Windows.Media.Imaging.CroppedBitmap(src, new(x, y, w, h));
        int height = width * h / w;
        var px = Imaging.Pixels(cut, width, height);
        for (int i = 0; i < px.Length; i += 3)
        {
            px[i] = (byte)Math.Clamp(1.3 * px[i] + 10, 0, 255);
            px[i + 1] = (byte)Math.Clamp(1.2 * px[i + 1] - 10, 0, 255);
            px[i + 2] = (byte)Math.Clamp(0.8 * px[i + 2] - 25, 0, 255);
        }
        var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null, px, width * 3)));
        using var o = File.Create(p);
        enc.Save(o);
        return p;
    }

    [Theory]
    [InlineData(0)] [InlineData(0.03)]
    public void Restored_and_cropped_versions_are_possible_matches_and_never_the_better_copy(double crop)
    {
        for (int s = 1; s <= 8; s++) Restore(Photo($@"lib\Wedding {s}.jpg", s, null, null), $@"src\Wedding {s} restored.jpg", crop);
        var m = Match("src", "lib");
        foreach (var f in Directory.GetFiles(P("src")))
        {
            Assert.True(m.TryGetValue(f, out var r), "No match for " + f);
            log.WriteLine($"{Path.GetFileName(f)} -> {r!.Existing.Name} {r.Level} {r.Evidence}");
            Assert.Equal((MatchLevel.Possible, true, MatchQuality.Same), (r.Level, r.Edited, r.Quality));
            Assert.Equal(Path.GetFileName(f).Replace(" restored", ""), r.Existing.Name);
        }
        foreach (var f in Directory.GetFiles(P("src"))) File.Move(f, P("lib", Path.GetFileName(f)));
        var groups = new DuplicateFinder(Indexer).Find(Scanner.Files(P("lib"), true).ToList(), true);
        Assert.Equal(8, groups.Count);
        Assert.All(groups, g => Assert.True(g.Edited && g.Files.Count == 2));
        var d = Difference.Find(Imaging.Load(P("lib", "Wedding 1.jpg"), 4096)!, Imaging.Load(P("lib", "Wedding 1 restored.jpg"), 4096)!);
        Assert.True(d.SameScene && d.Recolored);
    }

    [Fact]
    public void Edited_versions_are_not_looked_for_among_other_shots()
    {
        // Nearly the same picture, but the names or the dates say that these are two shots.
        Restore(Photo(@"lib\DSC_0412.jpg", 1, null, null), @"src\DSC_0413.jpg");
        var undated = Restore(Photo(@"lib\beach.jpg", 2, T), @"tmp\sea.jpg");
        Tools.ExifTool.Write(undated, P(@"src\sea.jpg"), ["-ExifIFD:DateTimeOriginal=2019:07:04 15:30:19"], default);
        Assert.Empty(Match("src", "lib"));
    }

    [Fact]
    public void Edited_version_that_kept_its_date_is_found_by_its_name()
    {
        var undated = Restore(Photo(@"lib\beach.jpg", 2, T), @"tmp\sea.jpg");
        Tools.ExifTool.Write(undated, Path.Combine(Dir("src"), "beach restored.jpg"), [$"-ExifIFD:DateTimeOriginal={T:yyyy:MM:dd HH:mm:ss}"], default);
        Assert.True(Match("src", "lib").Single().Value is { Level: MatchLevel.Possible, Edited: true });
    }

    [Fact]
    public void Alerts_ignore_list_follows_content()
    {
        var a = Photo(@"lib\x\a.jpg", 1, T); Dir("lib", "y"); File.Copy(a, P(@"lib\y\b.jpg")); Photo(@"lib2\c.jpg", 1, T);
        Catalog.SetMark(P("lib"), FolderMark.Collection, true); Catalog.SetMark(P("lib2"), FolderMark.Collection, true);
        var before = Snapshot(P("lib"));
        var alerts = new DuplicateAlerts(Indexer);
        var found = Assert.Single(alerts.Check(P("lib"), true).Alerts);
        Assert.Equal(MatchLevel.Exact, found.Group.Level);
        Assert.Equal(before, Snapshot(P("lib")));
        alerts.Ignore(found.Group);
        Assert.Empty(alerts.Check(P("lib"), true).Alerts);
        File.Move(P(@"lib\y\b.jpg"), P(@"lib\renamed.jpg"));
        Assert.Empty(new DuplicateAlerts(Indexer).Check(P("lib"), true).Alerts);
        File.Copy(a, P(@"lib\third.jpg"));
        Assert.Equal(3, Assert.Single(alerts.Check(P("lib"), true).Alerts).Group.Files.Count);
        Catalog.StopIgnoring(Catalog.Ignored()[0].Id);
        File.Delete(P(@"lib\third.jpg"));
        Assert.Single(alerts.Check(P("lib"), true).Alerts);
    }

    [Fact]
    public void Bursts_in_a_collection_raise_no_alerts_but_compressed_copies_do()
    {
        for (int shot = 0; shot < 4; shot++) Photo($@"lib\DSC_{shot}.jpg", 2, T, shot: shot);
        Catalog.SetMark(P("lib"), FolderMark.Collection, true);
        var alerts = new DuplicateAlerts(Indexer);
        Assert.Empty(alerts.Check(P("lib"), true).Alerts);
        Compress(P(@"lib\DSC_2.jpg"), @"lib\small.jpg", 900, 75, true);
        var g = Assert.Single(alerts.Check(P("lib"), true).Alerts).Group;
        Assert.Equal(["DSC_2.jpg", "small.jpg"], g.Files.Select(f => f.Name));
        Assert.Equal("DSC_2.jpg", g.SuggestedBest.Name);
    }

    [Fact]
    public void Takeout_json_is_paired_despite_altered_names()
    {
        string longName = "PXL_20210203_040506789.PORTRAIT-01.COVER_long_original_name.jpg";
        string[] files = ["IMG_1.jpg", "IMG_1.jpg.json", "IMG_2.jpg", "IMG_2.jpg.supplemental-metadata.json", "IMG_3(1).jpg", "IMG_3.jpg(1).json", "IMG_4.jpg", "IMG_4-edited.jpg",
            "IMG_4.jpg.supplemental-me.json", "IMG_5(2).jpg", "IMG_5.jpg.supplemental-metadata(2).json", longName, longName[..46] + ".json", "lonely.jpg"];
        var m = Takeout.PairJson(files);
        Assert.Equal("IMG_1.jpg.json", m["IMG_1.jpg"]); Assert.Equal("IMG_2.jpg.supplemental-metadata.json", m["IMG_2.jpg"]);
        Assert.Equal("IMG_3.jpg(1).json", m["IMG_3(1).jpg"]); Assert.Equal("IMG_4.jpg.supplemental-me.json", m["IMG_4-edited.jpg"]);
        Assert.Equal("IMG_5.jpg.supplemental-metadata(2).json", m["IMG_5(2).jpg"]); Assert.Equal(longName[..46] + ".json", m[longName]);
        Assert.False(m.ContainsKey("lonely.jpg"));
    }

    [Fact]
    public void Dates_come_from_the_best_source()
    {
        MediaInfo Info(string p) => MetadataReader.Read(Scanner.Describe(p)!);
        Assert.Equal((T, DateSource.Embedded), (Info(Photo(@"d\IMG_20100101_010101.jpg", 1, T)).Taken!.Value, DateSource.Embedded));
        Assert.Equal(new DateTime(2010, 1, 2, 3, 4, 5), Info(Photo(@"d\IMG_20100102_030405.jpg", 1, null)).Taken);
        Assert.Equal(DateSource.FolderName, Info(Photo(@"2012-05-06 Picnic\x.jpg", 1, null)).TakenFrom);
        Assert.True(Info(Photo(@"Italy 2014\x.jpg", 1, null)).LowConfidenceDate);
        Assert.Equal(1965, Info(Photo(@"d\old.jpg", 1, new(1965, 5, 5, 12, 0, 0))).Taken!.Value.Year);
        Assert.True(Info(Photo(@"d\scan.jpg", 1, new(2012, 5, 5, 12, 0, 0), "EPSON Perfection V600")).LowConfidenceDate);
        Assert.NotEqual(DateSource.Embedded, Info(Photo(@"d\default.jpg", 1, new(1980, 1, 1))).TakenFrom);
        Assert.Null(MetadataReader.DateFromName("DSC12345678"));
        Assert.Null(MetadataReader.DateFromName("20991399"));
    }
}
