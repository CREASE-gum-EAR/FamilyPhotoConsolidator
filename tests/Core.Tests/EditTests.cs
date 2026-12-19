using System.Windows.Media.Imaging;
using PhotoConsolidator.Core;
using Xunit;

namespace PhotoConsolidator.Tests;

public sealed class EditTests : Fixture
{
    static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    static readonly DateTime Noon = new(2019, 7, 4, 12, 30, 5);

    static EditOptions Tags(params (TagField, string)[] v) => new() { Values = v.ToDictionary(x => x.Item1, x => x.Item2), ReplaceExisting = true };
    static EditOptions Date(DateMode m, DateTime when = default, TimeSpan amount = default, bool replace = true, TimeZoneInfo? zone = null) =>
        new() { Date = m, When = when, Amount = amount, ReplaceExisting = replace, Zone = zone ?? NewYork, FromZone = NewYork };

    static TagState State(string f) => Tools.ExifTool.Read([f])[f];
    static MediaInfo Info(string f) => MetadataReader.Read(Scanner.Describe(f)!);

    OperationResult Edit(string file, EditOptions o) => Edit([file], o);
    OperationResult Edit(string[] files, EditOptions o)
    {
        var r = Run(Planner.Edit(files, o, Rules));
        Assert.True(r.Steps.All(s => s.Status == StepStatus.Done), string.Join("; ", r.Steps.Select(s => s.Detail)));
        return r;
    }

    void Undo()
    {
        var plan = Executor.PlanUndo(Executor.NextToUndo()!, Rules);
        plan.CollectionWarningWaived = true;
        var r = Run(plan);
        Assert.True(r.Steps.All(s => s.Status == StepStatus.Done), string.Join("; ", r.Steps.Select(s => s.Detail)));
    }

    /// <summary>A short test video; the codecs decide what it can be put into.</summary>
    string Video(string relative, params string[] codecs)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2:sample_rate=48000", "-ac", "2", .. codecs, p], default);
        Assert.True(code == 0, e);
        return p;
    }

    string Mp4(string relative) => Video(relative, "-c:v", "mpeg4", "-c:a", "aac", "-metadata", "creation_time=2019-07-04T16:30:05Z");

    /// <summary>A MOV whose header is stored compressed, as QuickTime did around 2000. Its header comes after the picture data, so no offsets change.</summary>
    string CompressedMov(string relative)
    {
        var p = Video(relative, "-c:v", "mjpeg", "-c:a", "adpcm_ima_qt", "-f", "mov");
        var bytes = File.ReadAllBytes(p);
        int at = 0;
        while (System.Text.Encoding.ASCII.GetString(bytes, at + 4, 4) != "moov") at += (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
        var moov = bytes[at..];
        using var packed = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(moov);
        static byte[] Box(string type, params byte[][] parts)
        {
            var body = parts.SelectMany(x => x).ToArray();
            var b = new byte[8 + body.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(b, 4);
            body.CopyTo(b, 8);
            return b;
        }
        var size = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(size, (uint)moov.Length);
        var header = Box("moov", Box("cmov", Box("dcom", "zlib"u8.ToArray()), Box("cmvd", size, packed.ToArray())));
        File.WriteAllBytes(p, [.. bytes[..at], .. header]);
        return p;
    }

    [Fact]
    public void Quicktime_movie_with_a_compressed_header_gets_its_location_in_a_new_mov()
    {
        var f = CompressedMov(@"v\old.mov");
        var sha = Hashing.Sha256(f);
        Assert.True(Containers.HasCompressedHeader(f));
        Assert.Equal(TagHome.NeedsUpgrade, TagMap.HomeOf(Scanner.Describe(f)!));
        var plan = Planner.Locate(new Dictionary<string, (double Lat, double Lon)?> { [f] = (25.55, -80.36) }, Rules);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(StepKind.Upgrade, step.Kind);
        Assert.Equal(".mov", Path.GetExtension(step.Dest));
        Assert.Contains("compressed", string.Join(" ", plan.Notes));
        Run(plan);
        Assert.Equal(sha, Hashing.Sha256(f));
        Assert.False(Containers.HasCompressedHeader(step.Dest!));
        Assert.Null(Containers.Compare(f, step.Dest!, default));
        Assert.True(Info(step.Dest!).HasGps);
        Assert.False(Containers.HasCompressedHeader(Mp4(@"v\new.mp4")));
    }

    static string Streams(string f) => Tools.Run("ffmpeg", ["-v", "error", "-i", f, "-map", "0:v", "-map", "0:a?", "-c", "copy", "-f", "streamhash", "-"], default).Output;

    // ---- tags ----

    [Fact]
    public void Edit_WritesTags_KeepsPictureAndOtherTags_AndUndoIsByteIdentical()
    {
        var f = Photo("a/x.jpg", 1, Noon, subsec: "123");
        File.SetLastWriteTimeUtc(f, new(2019, 7, 5, 1, 2, 3, DateTimeKind.Utc));
        var before = Snapshot(P("a"));
        var image = Hashing.ImageData(f);
        Edit(f, new() { Values = new() { [TagField.Title] = "Grandma's 80th â€“ ZÃ¼rich", [TagField.Caption] = "Line one\nLine two \\ back\\new", [TagField.Rating] = "4", [TagField.Copyright] = "=Â© -x" }, AddKeywords = ["family", "cake"] });
        var t = State(f);
        Assert.Equal("Grandma's 80th â€“ ZÃ¼rich", t.Value(TagField.Title));
        Assert.Equal("Line one\nLine two \\ back\\new", t.Value(TagField.Caption)!.Replace("\r", ""));
        Assert.Equal("4", t.Value(TagField.Rating));
        Assert.Equal("=Â© -x", t.Value(TagField.Copyright));
        Assert.Equal(["cake", "family"], t.Keywords.Order());
        Assert.Equal("TestCam X1", t.Value(TagField.Model));
        Assert.Equal("123", t.One("ExifIFD:SubSecTimeOriginal"));
        Assert.Equal(image, Hashing.ImageData(f));
        Assert.Equal(new(2019, 7, 5, 1, 2, 3, DateTimeKind.Utc), File.GetLastWriteTimeUtc(f)); // kept unless asked
        Assert.Equal(4, Info(f).Rating);
        Undo();
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Fact]
    public void Edit_FillsOnlyEmptyFieldsByDefault()
    {
        var f = Photo("a/x.jpg", 1, Noon);
        var plan = Planner.Edit([f], new() { Values = new() { [TagField.Model] = "Other", [TagField.Title] = "New" } }, Rules);
        Assert.Equal([TagField.Title], plan.Items[0].Edit!.Changes.Select(c => c.Field));
        Assert.Equal(Outcome.NoChange, Planner.Edit([f], new() { Values = new() { [TagField.Model] = "Other" } }, Rules).Items[0].Outcome);
    }

    [Fact]
    public void Edit_RemovesTags()
    {
        var f = Photo("a/x.jpg", 1, Noon);
        Edit(f, new() { Values = new() { [TagField.Gps] = "47.376900, -8.541700", [TagField.Title] = "T" }, AddKeywords = ["a", "b"] });
        Assert.Equal((47.3769, -8.5417), (Math.Round(Info(f).Latitude!.Value, 4), Math.Round(Info(f).Longitude!.Value, 4)));
        Edit(f, new() { Values = new() { [TagField.Gps] = "", [TagField.Title] = "" }, RemoveKeywords = ["A"] });
        var t = State(f);
        Assert.Null(t.Gps);
        Assert.Null(t.Value(TagField.Title));
        Assert.Equal(["b"], t.Keywords);
        Assert.False(t.Has("GPS:"));
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tif")]
    public void Edit_WorksForOtherPhotoFormats(string ext)
    {
        var f = P("a", "x" + ext);
        using (var s = File.OpenRead(Photo("j/x.jpg", 2)))
        {
            BitmapEncoder enc = ext == ".png" ? new PngBitmapEncoder() : new TiffBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad)));
            Dir("a");
            using var o = File.Create(f);
            enc.Save(o);
        }
        var before = Snapshot(P("a"));
        Edit(f, Tags((TagField.Title, "T"), (TagField.Rating, "5")));
        Edit(f, Date(DateMode.Set, Noon));
        Assert.Equal("T", State(f).Value(TagField.Title));
        Assert.Equal(Noon, Info(f).Taken);
        Undo(); Undo();
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Theory]
    [InlineData("100% fun %f %d [x] (1) & 'q' #1 â€“ ÃœnÃ¯ å†™çœŸ")]
    [InlineData("long")]
    public void Edit_CopesWithAwkwardPaths(string name)
    {
        var dir = name == "long" ? Path.Combine(Enumerable.Repeat("a fairly long folder name used many times", 7).ToArray()) : name;
        var f = Photo(Path.Combine(dir, name + ".jpg"), 1, Noon);
        Edit(f, Tags((TagField.Title, "T")));
        Assert.Equal("T", State(f).Value(TagField.Title));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(f)!));
        var v = Video(Path.Combine(dir, "v.wmv"), "-c:v", "wmv2", "-c:a", "wmav2");
        Edit(v, Tags((TagField.Title, "T")));
        Assert.Equal("T", Info(v).Title);
    }

    [Fact]
    public void Edit_InMixedSelection_ListsWhatCannotHoldTags()
    {
        var (a, b) = (Photo("a/x.jpg", 1), P("a", "y.gif"));
        using (var s = File.OpenRead(a)) { var enc = new GifBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(s)); using var o = File.Create(b); enc.Save(o); }
        var plan = Planner.Edit([a, b], Tags((TagField.Title, "T")), Rules);
        Assert.Equal(Outcome.Blocked, plan.Items.Single(i => i.Source.Path == b).Outcome);
        Assert.Contains(plan.Warnings, w => w.Contains("cannot hold tags"));
        Assert.Single(plan.Steps);
    }

    [Fact]
    public void Edit_InCollection_NeedsSecondWarning_AndProtectedIsBlocked()
    {
        var f = Photo("col/x.jpg", 1);
        var g = Photo("safe/x.jpg", 2);
        Catalog.SetMark(P("col"), FolderMark.Collection, true);
        Catalog.SetMark(P("safe"), FolderMark.Protected, true);
        var plan = Planner.Edit([f], Tags((TagField.Title, "T")), Rules);
        Assert.Throws<InvalidOperationException>(() => plan.Confirm());
        plan.CollectionWarningWaived = true;
        Assert.Equal(StepStatus.Done, Run(plan).Steps[0].Status);
        Assert.False(Executor.PlanUndo(Executor.NextToUndo()!, Rules).CanConfirm);
        Assert.Equal(Outcome.Blocked, Planner.Edit([g], Tags((TagField.Title, "T")), Rules).Items[0].Outcome);
    }

    [Fact]
    public void Edit_FileChangedAfterPreview_IsSkipped()
    {
        var f = Photo("a/x.jpg", 1);
        var plan = Planner.Edit([f], Tags((TagField.Title, "T")), Rules);
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-3));
        var before = Snapshot(P("a"));
        Assert.Equal(StepStatus.Skipped, Run(plan).Steps[0].Status);
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Fact]
    public void Edit_DamagedResult_IsDiscarded()
    {
        var f = Photo("a/x.jpg", 1);
        var before = Snapshot(P("a"));
        Executor.AfterCopyWritten = t => { var b = File.ReadAllBytes(t); b[^500] ^= 0x55; File.WriteAllBytes(t, b); };
        Assert.Equal(StepStatus.Failed, Run(Planner.Edit([f], Tags((TagField.Title, "T")), Rules)).Steps[0].Status);
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Fact]
    public void Edit_CutOffMidway_CanBeResumedAndUndone()
    {
        var files = Enumerable.Range(0, 4).Select(i => Photo($"a/{i}.jpg", i + 1, Noon)).ToArray();
        var before = Snapshot(P("a"));
        int n = 0;
        Executor.AfterCopyWritten = _ => { if (++n == 3) throw new ApplicationException("power cut"); };
        Assert.Throws<ApplicationException>(() => Run(Planner.Edit(files, Tags((TagField.Title, "T")), Rules)));
        Executor.AfterCopyWritten = null;
        var again = new Executor(Catalog, Trash);
        var r = again.Resume(again.Interrupted().Single().Id);
        Assert.All(r.Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.All(files, f => Assert.Equal("T", State(f).Value(TagField.Title)));
        Assert.Equal(4, Directory.GetFiles(P("a")).Length);
        Undo();
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Fact]
    public void EditedPhoto_IsStillRecognizedWhenItsOriginalIsCopiedAgain()
    {
        var f = Photo("old/x.jpg", 1, Noon);
        Dir("col");
        Run(Planner.Transfer([f], P("col"), false, Rules));
        Edit(P("col", "x.jpg"), Tags((TagField.Title, "T")));
        Assert.DoesNotContain(LeaveMatches(Planner.Transfer([f], P("col"), false, Rules)).Steps, s => s.Kind == StepKind.Copy);
    }

    // ---- dates ----

    [Theory]
    [InlineData("2019-07-04 12:00", "-04:00")]
    [InlineData("2019-01-04 12:00", "-05:00")]
    public void Date_UsesTheOffsetOfThatDay(string when, string offset)
    {
        var (f, v) = (Photo("a/x.jpg", 1), Mp4("a/v.mp4"));
        var t = DateTime.Parse(when, System.Globalization.CultureInfo.InvariantCulture);
        var streams = Streams(v);
        Edit([f, v], Date(DateMode.Set, t));
        Assert.Equal(offset, State(f).One("ExifIFD:OffsetTimeOriginal"));
        Assert.Equal(t, Info(f).Taken);
        Assert.Equal(t, Info(v).Taken);
        Assert.EndsWith(offset, State(v).One("Keys:CreationDate"));
        Assert.Equal(TagMap.DateText(t - NewYork.GetUtcOffset(t)), State(v).One("QuickTime:CreateDate"));
        Assert.Equal(streams, Streams(v));
    }

    [Fact]
    public void Date_ShiftSequenceAndZones()
    {
        var (a, b) = (Photo("a/1.jpg", 1, Noon), Photo("a/2.jpg", 2, Noon.AddMinutes(1)));
        Edit([a, b], Date(DateMode.Shift, amount: TimeSpan.FromMinutes(-90)));
        Assert.Equal(Noon.AddMinutes(-90), Info(a).Taken);
        Edit([b, a], Date(DateMode.Sequence, new(1975, 6, 1, 10, 0, 0), TimeSpan.FromSeconds(30)));
        Assert.Equal((new DateTime(1975, 6, 1, 10, 0, 0), new DateTime(1975, 6, 1, 10, 0, 30)), (Info(a).Taken!.Value, Info(b).Taken!.Value));
        Edit(a, Date(DateMode.Set, Noon));
        Edit(a, Date(DateMode.LabelZone, zone: TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich")));
        Assert.Equal((Noon, "+02:00"), (Info(a).Taken!.Value, State(a).One("ExifIFD:OffsetTimeOriginal")));
        Edit(a, Date(DateMode.ConvertZone, zone: TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich")));
        Assert.Equal(Noon.AddHours(6), Info(a).Taken);
    }

    [Fact]
    public void Date_LabelOnly_ChangesTheOffsetEvenWhenTheClockStays()
    {
        var f = Photo("a/x.jpg", 1, Noon);
        Edit(f, Date(DateMode.LabelZone));
        Assert.Equal("-04:00", State(f).One("ExifIFD:OffsetTimeOriginal"));
    }

    [Fact]
    public void ApproximateDate_IsMarked_NeverSortedFiner_AndCleared()
    {
        var f = Photo("a/x.jpg", 1);
        Edit(f, Date(DateMode.ApproximateYear, new(1975, 3, 3)));
        Assert.Contains("approximate date: year", State(f).Keywords);
        Assert.Equal(("year", new DateTime(1975, 7, 1, 12, 0, 0)), (Info(f).ApproximateTo, Info(f).Taken!.Value));
        var plan = Planner.Sort([f], P("out"), new([SortKey.Year, SortKey.Month]), false, Rules);
        Assert.Contains(@"1975\Unknown month", plan.Items[0].Final);
        Edit(f, Date(DateMode.Set, Noon));
        Assert.Empty(State(f).Keywords);
        Assert.Null(Info(f).ApproximateTo);
    }

    [Fact]
    public void Date_VeryOld_AndFileTimesWhenAsked()
    {
        var (f, v) = (Photo("a/x.jpg", 1), Mp4("a/v.mp4"));
        var t = new DateTime(1931, 5, 6, 12, 0, 0);
        Edit([f, v], Date(DateMode.Set, t) with { MatchFileTimes = true });
        Assert.Equal((t, t), (Info(f).Taken!.Value, Info(v).Taken!.Value));
        Assert.Equal(t - NewYork.GetUtcOffset(t), File.GetLastWriteTimeUtc(f));
    }

    [Fact]
    public void Date_FromTheFileModifiedOrCreatedTime_AsClockTimeInTheChosenZone()
    {
        var (a, b, c) = (Photo("a/1.jpg", 1), Photo("a/2.jpg", 2), Photo("a/3.jpg", 3, Noon));
        // Summer and winter instants: the offset must follow daylight saving in New York on each day.
        var (summer, winter) = (new DateTime(2018, 7, 4, 19, 30, 0, DateTimeKind.Utc), new DateTime(2018, 1, 10, 17, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(a, summer); File.SetCreationTimeUtc(a, winter);
        File.SetLastWriteTimeUtc(b, winter); File.SetCreationTimeUtc(b, summer);
        File.SetLastWriteTimeUtc(c, summer);
        // Only files without a date of their own, unless replacing is asked for.
        var plan = Planner.Edit([a, b, c], Date(DateMode.FileModified, replace: false), Rules);
        Assert.Equal(Outcome.NoChange, plan.Items.Single(i => i.Source.Path == c).Outcome);
        Run(plan);
        Assert.Equal((new DateTime(2018, 7, 4, 15, 30, 0), new DateTime(2018, 1, 10, 12, 0, 0)), (Info(a).Taken!.Value, Info(b).Taken!.Value));
        Assert.Equal("-04:00", State(a).One("ExifIFD:OffsetTimeOriginal"));
        Assert.Equal(Noon, Info(c).Taken);
        Edit([a, b], Date(DateMode.FileCreated));
        Assert.Equal((new DateTime(2018, 1, 10, 12, 0, 0), new DateTime(2018, 7, 4, 15, 30, 0)), (Info(a).Taken!.Value, Info(b).Taken!.Value));
        Assert.Equal("-05:00", State(a).One("ExifIFD:OffsetTimeOriginal"));
    }

    [Fact]
    public void Date_DoesNotTurnAGuessIntoAFact()
    {
        var f = Photo("a/x.jpg", 1); // only has a file date
        Assert.Equal(Outcome.NoChange, Planner.Edit([f], Date(DateMode.Shift, amount: TimeSpan.FromHours(1)), Rules).Items[0].Outcome);
        var g = Photo("a/IMG_20150203_040506.jpg", 2);
        Edit(g, Date(DateMode.FromFile) with { Names = new Dictionary<string, NameReading> { [g] = new("*{YYYY}{MM}{DD}_{hh}{mm}{ss}*") } });
        Assert.Equal((new DateTime(2015, 2, 3, 4, 5, 6), DateSource.Embedded), (Info(g).Taken!.Value, Info(g).TakenFrom));
    }

    // ---- video ----

    [Fact]
    public void Video_TagsGoIntoTheFile_AndUndoIsByteIdentical()
    {
        var v = Mp4("a/v.mp4");
        var before = Snapshot(P("a"));
        var streams = Streams(v);
        Edit(v, new() { Values = new() { [TagField.Title] = "Beach", [TagField.Caption] = "C", [TagField.Rating] = "3", [TagField.Gps] = "47.376900, 8.541700", [TagField.Make] = "Canon", [TagField.Model] = "HV20" }, AddKeywords = ["sea"] });
        Assert.Equal(streams, Streams(v));
        var i = Info(v);
        Assert.Equal(("Beach", 3, 47.3769, "HV20"), (i.Title, i.Rating, Math.Round(i.Latitude!.Value, 4), i.CameraModel));
        Assert.Equal(["sea"], i.Keywords);
        Assert.Equal((320, 240, 2), (i.Width, i.Height, (int)Math.Round(i.DurationSeconds!.Value)));
        Assert.Single(Directory.GetFiles(P("a")));
        Undo();
        Assert.Equal(before, Snapshot(P("a")));
    }

    public static TheoryData<string, string, string[]> OldVideos => new()
    {
        { "mj.avi", ".mov", ["-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-c:a", "pcm_s16le"] },
        { "dv.avi", ".mov", ["-c:v", "dvvideo", "-s", "720x576", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le"] },
        { "xvid.avi", ".mp4", ["-c:v", "mpeg4", "-vtag", "xvid", "-bf", "2", "-c:a", "ac3"] },
        { "cam.mts", ".mp4", ["-c:v", "libopenh264", "-c:a", "ac3", "-f", "mpegts", "-mpegts_m2ts_mode", "1"] },
        { "pcm.mts", ".mov", ["-c:v", "libopenh264", "-c:a", "pcm_bluray", "-f", "mpegts", "-mpegts_m2ts_mode", "1"] },
        { "old.mpg", ".mp4", ["-c:v", "mpeg2video", "-c:a", "mp2"] },
        { "some.mkv", ".mp4", ["-c:v", "libopenh264", "-c:a", "aac"] },
    };

    [Theory]
    [MemberData(nameof(OldVideos))]
    public void Upgrade_KeepsStreamsAndOriginal_AndLeavesNoSidecar(string name, string ext, string[] codecs)
    {
        var v = Video("a/" + name, codecs);
        var sha = Hashing.Sha256(v);
        var plan = Planner.Edit([v], Date(DateMode.Set, Noon) with { AddKeywords = ["old tape"] }, Rules);
        Assert.Equal(ext, Path.GetExtension(plan.Items[0].Final));
        var r = Run(plan);
        Assert.True(r.Steps[0].Status == StepStatus.Done, r.Steps[0].Detail);
        var made = plan.Items[0].Final!;
        Assert.Null(Containers.Compare(v, made, default));
        Assert.Equal((Noon, sha), (Info(made).Taken!.Value, Info(made).OriginalSha));
        Assert.Equal(["old tape"], Info(made).Keywords);
        Assert.Equal(sha, Hashing.Sha256(v));
        Assert.Equal(2, Directory.GetFiles(P("a")).Length);
        Assert.Equal((v, made), Catalog.Reviews().Select(x => (x.Original, x.Upgraded)).Single());

        // The original turning up again is recognized.
        Dir("col");
        Run(Planner.Transfer([made], P("col"), false, Rules));
        Assert.DoesNotContain(LeaveMatches(Planner.Transfer([v], P("col"), false, Rules)).Steps, s => s.Kind == StepKind.Copy);
    }

    [Fact]
    public void Upgrade_FailedVerification_DiscardsTheNewFile()
    {
        var v = Video("a/x.avi", "-c:v", "mpeg4", "-c:a", "ac3");
        var other = Video("b/y.mp4", "-c:v", "mpeg4", "-q:v", "20", "-c:a", "ac3");
        var before = Snapshot(P("a"));
        Executor.AfterCopyWritten = t => File.Copy(other, t, true);
        var s = Run(Planner.Upgrade([v], Rules)).Steps[0];
        Assert.Equal(StepStatus.Failed, s.Status);
        Assert.Contains("discarded", s.Detail);
        Assert.Equal(before, Snapshot(P("a")));
        Assert.Empty(Catalog.Reviews());
    }

    [Fact]
    public void Upgrade_Undo_RemovesTheNewFile_ButNeverTheLastOne()
    {
        var v = Video("a/x.avi", "-c:v", "mpeg4", "-c:a", "ac3");
        var before = Snapshot(P("a"));
        Run(Planner.Upgrade([v], Rules));
        Undo();
        Assert.Equal(before, Snapshot(P("a")));
        Run(Planner.Upgrade([v], Rules));
        var op = Executor.NextToUndo()!;
        File.Delete(v);
        Assert.Empty(Executor.PlanUndo(op, Rules).Steps);
    }

    [Fact]
    public void VideoThatCannotBeUpgraded_UsesASidecar()
    {
        var v = Video("a/x.wmv", "-c:v", "wmv2", "-c:a", "wmav2");
        var before = Snapshot(P("a"));
        var plan = Planner.Edit([v], Date(DateMode.Set, Noon) with { AddKeywords = ["k"] }, Rules);
        Assert.Contains(plan.Warnings, w => w.Contains("sidecar"));
        Assert.Equal(StepStatus.Done, Run(plan).Steps[0].Status);
        Assert.True(File.Exists(v + ".xmp"));
        Assert.Equal((Noon, DateSource.Sidecar), (Info(v).Taken!.Value, Info(v).TakenFrom));
        Assert.Equal(["k"], Info(v).Keywords);
        Edit(v, Tags((TagField.Rating, "2")));
        Assert.Equal((2, Noon), (Info(v).Rating!.Value, Info(v).Taken!.Value));
        Undo(); Undo();
        Assert.Equal(before, Snapshot(P("a")));
        Assert.Equal(Outcome.Blocked, Planner.Upgrade([v], Rules).Items[0].Outcome);
    }

    // ---- Takeout ----

    [Fact]
    public void ImportTakeout_FillsOnlyConfirmedMatches()
    {
        var mine = Photo("mine/A.jpg", 1);
        var dated = Photo("mine/B.jpg", 2, Noon);
        foreach (var (src, n) in new[] { (mine, "g1"), (dated, "g2") })
        {
            Dir("takeout");
            File.Copy(src, P("takeout", n + ".jpg"));
            Text($"takeout/{n}.jpg.json", "{\"title\":\"" + n + ".jpg\",\"description\":\"Lake\",\"favorited\":true,\"photoTakenTime\":{\"timestamp\":\"1562257805\"},\"geoData\":{\"latitude\":47.3769,\"longitude\":8.5417}}");
        }
        Photo("takeout/none.jpg", 7);
        var untouched = Snapshot(P("takeout"));
        var plan = Planner.ImportTakeout([P("takeout")], P("mine"), false, FavoriteAs.Keyword, NewYork, false, Rules);
        var r = Run(plan);
        Assert.All(r.Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.Equal(new DateTime(2019, 7, 4, 12, 30, 5), Info(mine).Taken);
        Assert.Equal(Noon, Info(dated).Taken);
        Assert.All(new[] { mine, dated }, f =>
        {
            var t = State(f);
            Assert.Equal("Lake", t.Value(TagField.Caption));
            Assert.Equal(["Google favorite"], t.Keywords);
            Assert.NotNull(t.Gps);
        });
        Assert.Equal(untouched, Snapshot(P("takeout")));
    }

    [Fact]
    public void OlderCatalog_IsBackedUpAndUpgraded_KeepingUndoHistoryAndMarks()
    {
        var path = P("v1", "catalog.db");
        Dir("v1");
        var f = Photo("a/x.jpg", 1);
        using (var c = new Catalog(path))
        {
            c.SetMark(P("a"), FolderMark.Collection, true);
            new Executor(c, Trash).Run(Planner.Transfer([f], Dir("b"), false, Rules).Confirm());
        }
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "ALTER TABLE step DROP COLUMN payload; DROP TABLE review; PRAGMA user_version=1";
            q.ExecuteNonQuery();
        }
        using var again = new Catalog(path);
        Assert.Single(again.Rules().Collections);
        Assert.Single(Directory.GetFiles(P("v1", "Backups")));
        var ex = new Executor(again, Trash);
        Assert.All(ex.Run(ex.PlanUndo(ex.NextToUndo()!, Rules).Confirm()).Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.False(File.Exists(P("b", "x.jpg")));
    }
}
