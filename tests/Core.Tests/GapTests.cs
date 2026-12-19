using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PhotoConsolidator.Core;
using Visual = PhotoConsolidator.Core.Visual;
using Xunit;
using Xunit.Abstractions;

namespace PhotoConsolidator.Tests;

/// <summary>Damage, checks against the drive, HEIC and TIFF, strictness, videos, missing tags, any tag, differences, export and import.</summary>
public sealed class GapTests(ITestOutputHelper log) : Fixture
{
    static readonly DateTime T = new(2019, 7, 4, 15, 30, 12);
    static readonly string Heic = Path.Combine(AppContext.BaseDirectory, "Data", "generated.heic");

    static MediaInfo Info(string f) => MetadataReader.Read(Scanner.Describe(f)!);
    static TagState State(string f) => Tools.ExifTool.Read([f])[f];
    static EditOptions Tags(params (TagField, string)[] v) => new() { Values = v.ToDictionary(x => x.Item1, x => x.Item2), ReplaceExisting = true };
    string Put(string relative, string from) { var p = P(relative); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.Copy(from, p); return p; }
    static void AllDone(OperationResult r) => Assert.True(r.Steps.All(s => s.Status == StepStatus.Done), string.Join("; ", r.Steps.Select(s => s.Detail)));
    Dictionary<string, MatchResult> Match(string src, string lib) => new Matcher(Indexer).Match(Scanner.Files(P(src), true).ToList(), Scanner.Files(P(lib), true).ToList());

    void Undo()
    {
        var plan = Executor.PlanUndo(Executor.NextToUndo()!, Rules);
        plan.CollectionWarningWaived = true;
        AllDone(Run(plan));
    }

    string Tiff(string relative, int scene, TiffCompressOption how = TiffCompressOption.Lzw)
    {
        var p = P(relative);
        var src = Imaging.Load(Photo($"tmp/t{scene}.jpg", scene, T), 900)!;
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var enc = new TiffBitmapEncoder { Compression = how };
        enc.Frames.Add(BitmapFrame.Create(src));
        using var o = File.Create(p);
        enc.Save(o);
        return p;
    }

    /// <summary>A moving scene. Different kinds give different videos.</summary>
    string Video(string relative, string kind, string size = "1280x720", int seconds = 8, int quality = 3, DateTime? utc = null)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        string[] date = utc is { } t ? ["-metadata", $"creation_time={t:yyyy-MM-ddTHH:mm:ssZ}"] : [];
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", $"{kind}=size=1280x720:rate=25", "-t", $"{seconds}", "-vf", $"scale={size.Replace('x', ':')}", "-c:v", "mpeg4", "-q:v", $"{quality}", .. date, p], default);
        Assert.True(code == 0, e);
        return p;
    }

    string Smaller(string video, string relative, bool keepDate)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-i", video, "-vf", "scale=640:360", "-r", "24", "-c:v", "mpeg4", "-q:v", "9", "-map_metadata", keepDate ? "0" : "-1", p], default);
        Assert.True(code == 0, e);
        return p;
    }

// ---- old video formats ----

    string Convert(string video, string relative, params string[] args)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-i", video, .. args, p], default);
        Assert.True(code == 0, e);
        return p;
    }

    [Fact]
    public void WmvExports_OfOneVideo_AreMatched_AndTheirExportDateIsNotBelieved()
    {
        var film = Video(@"tmp\film.mp4", "testsrc2");
        // The same 4:3 picture, once with narrow dots. Movie Maker gave each export its own date.
        var full = Convert(film, @"lib\full.wmv", "-vf", "scale=720:480,setsar=8/9", "-c:v", "wmv2", "-b:v", "3M", "-metadata", "creation_time=2008-12-02T04:08:58Z");
        var low = Convert(film, @"lib\low.wmv", "-vf", "scale=320:240,setsar=1", "-c:v", "wmv2", "-b:v", "500k", "-metadata", "creation_time=2008-12-01T22:58:42Z");
        Assert.True(Info(full).LowConfidenceDate);
        Assert.InRange(Info(full).DurationSeconds!.Value, 7.8, 8.2);
        Assert.InRange(Info(full).DotShape, 0.88, 0.9);
        var g = Assert.Single(new DuplicateFinder(Indexer).Find(Scanner.Files(P("lib"), true).ToList(), true));
        Assert.Equal((MatchLevel.CompressedCopy, "full.wmv"), (g.Level, g.SuggestedBest.Name));
        Assert.Equal(2, g.Files.Count);
        Assert.Equal(low, g.Files[1].Path);
    }

    [Theory]
    [InlineData("a.mpg")] [InlineData("a.vob")]
    public void MpegLength_IsMeasured_NotEstimated(string name)
    {
        // Far less data than the header announces, which is what misleads an estimate.
        var f = Convert(Video(@"tmp\film.mp4", "testsrc2"), @"lib\" + name, "-vf", "scale=720:480,setsar=32/27", "-c:v", "mpeg2video", "-q:v", "20", "-maxrate", "8M", "-bufsize", "2M", "-f", "vob");
        var i = Info(f);
        Assert.Equal(MediaKind.Video, FileTypes.KindOf(f));
        Assert.InRange(i.DurationSeconds!.Value, 7.7, 8.3);
        Assert.InRange(i.DotShape, 1.18, 1.19);
    }

    [Fact]
    public void DvdFiles_KeepTheirTagsBesideThem_AndRenamingWarns()
    {
        var f = Convert(Video(@"tmp\film.mp4", "testsrc2"), @"dvd\VTS_01_1.VOB", "-c:v", "mpeg2video", "-f", "vob");
        Text(@"dvd\VTS_01_0.IFO", "x");
        var sha = Hashing.Sha256(f);
        AllDone(Run(Planner.Edit([f], Tags((TagField.Title, "Recital")), Rules)));
        Assert.Equal(("Recital", sha), (Info(f).Title, Hashing.Sha256(f)));
        Assert.True(File.Exists(f + ".xmp"));
        Undo();
        Assert.False(File.Exists(f + ".xmp"));
        var plan = Planner.Rename([f], new("dance"), Rules);
        Assert.Contains(plan.Warnings, w => w.Contains("parts of a DVD"));
    }

    [Theory]
    [InlineData("a.mpg", "mpeg2video", "vob")] [InlineData("a.mts", "mpeg2video", "mpegts")] [InlineData("a.wmv", "wmv2", "asf")] [InlineData("a.mp4", "mpeg4", "mp4")]
    public void AMomentOfAVideo_IsExactlyThatMoment(string name, string codec, string format)
    {
        // Brightness rises steadily, so it tells the time.
        var p = P(@"lib\" + name);
        Dir("lib");
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "color=gray:size=320x240:rate=25,format=gray,geq=lum='40+20*T',format=yuv420p", "-t", "8", "-c:v", codec, "-q:v", "2", "-f", format, p], default);
        Assert.True(code == 0, e);
        double Light(double s) => Imaging.Pixels(VideoFrames.At(p, s, 64, 64)!, 8, 8).Average(b => (double)b);
        double start = Light(0), perSecond = (Light(7) - start) / 7;
        foreach (var s in new[] { 0.64, 1.76, 4.0, 5.12, 7.36 }) Assert.InRange((Light(s) - start) / perSecond, s - 0.12, s + 0.12);
    }
    [Theory]
    [InlineData("2005:05:01:23:04:25", "hp PhotoSmart 720", null, "hp PhotoSmart 720")]
    [InlineData("2008:05:03 17:15:25", "OLYMPUS u1030SW/S1030SW", "OLYMPUS", "u1030SW/S1030SW")]
    [InlineData("2007:05:27 06:04:45", "CanonMVI01", "Canon", null)]
    [InlineData(null, "GPAC/avilib", null, null)] // a converter, not a camera
    public void AviFromACamera_GivesDateAndCamera_AndKeepsThemWhenUpgraded(string? date, string software, string? make, string? model)
    {
        var p = P(@"lib\clip.avi");
        Dir("lib");
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=15", "-t", "4", "-c:v", "mjpeg", "-metadata", "comment=" + software, p], default);
        Assert.True(code == 0, e);
        // ffmpeg always names itself as the software, so let the comment take that place.
        var b = File.ReadAllBytes(p);
        "IXXX"u8.CopyTo(b.AsSpan(b.AsSpan().IndexOf("ISFT"u8)));
        "ISFT"u8.CopyTo(b.AsSpan(b.AsSpan().IndexOf("ICMT"u8)));
        if (date is not null)
        {
            // Cameras put the date in the header, where ffmpeg leaves room after the list of streams.
            int at = b.AsSpan().IndexOf("JUNK"u8), size = BitConverter.ToInt32(b, at + 4);
            at += 8 + size + b.AsSpan(at + 8 + size).IndexOf("JUNK"u8);
            size = BitConverter.ToInt32(b, at + 4);
            Assert.True(size >= date.Length);
            b.AsSpan(at + 8, size).Clear();
            "IDIT"u8.CopyTo(b.AsSpan(at));
            System.Text.Encoding.ASCII.GetBytes(date).CopyTo(b, at + 8);
        }
        File.WriteAllBytes(p, b);
        void Check(string path)
        {
            var i = MetadataReader.Read(Scanner.Describe(path)!);
            Assert.Equal((make, model), (i.Make, i.CameraModel));
            Assert.Equal(date is null, i.LowConfidenceDate);
            if (date is not null) Assert.Equal(DateTime.ParseExact(date.Remove(10, 1), "yyyy:MM:ddHH:mm:ss", null), i.Taken);
        }
        Check(p);
        Assert.All(Run(Planner.Edit([p], new() { AddKeywords = ["a"], UpgradeVideos = true }, Rules)).Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Check(P(@"lib\clip.mov"));
    }

    [Fact]
    public void SoundThatNoLongerFitsThePicture_IsNoticed()
    {
        Dir("lib");
        var (a, b) = (P(@"lib\a.mp4"), P(@"lib\b.mp4"));
        Tools.Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25", "-f", "lavfi", "-i", "sine", "-t", "4", "-c:v", "mpeg4", "-c:a", "aac", a], default);
        Tools.Run("ffmpeg", ["-v", "error", "-itsoffset", "0.16", "-i", a, "-i", a, "-map", "0:v", "-map", "1:a", "-c", "copy", b], default);
        Assert.Null(Containers.Compare(a, a, default));
        Assert.Equal("the sound no longer fits the picture", Containers.Compare(a, b, default));
    }
    /// <summary>The smallest disc image a DVD reader would accept: a volume, VIDEO_TS, a menu and a film in two parts.</summary>
    string DiscImage(string relative, byte[] menu, byte[] film, bool menuIsFilm = false)
    {
        const int Sector = 2048;
        static int Up(int n) => (n + Sector - 1) / Sector;
        static byte[] Record(string name, int sector, int size, bool folder)
        {
            var r = new byte[(33 + name.Length + 1) / 2 * 2];
            r[0] = (byte)r.Length;
            BitConverter.GetBytes(sector).CopyTo(r, 2); BitConverter.GetBytes(size).CopyTo(r, 10);
            r[25] = (byte)(folder ? 2 : 0); r[32] = (byte)name.Length;
            System.Text.Encoding.ASCII.GetBytes(name).CopyTo(r, 33);
            return r;
        }
        int half = film.Length / 2 / Sector * Sector, a = 20 + Up(menu.Length), b = a + half / Sector;
        var disc = new byte[(b + Up(film.Length - half)) * Sector];
        void Put(int sector, byte[] data, int at = 0) => data.CopyTo(disc, sector * Sector + at);
        Put(16, System.Text.Encoding.ASCII.GetBytes("\u0001CD001"));
        Put(16, Record("\0", 18, Sector, true), 156);
        Put(18, Record("VIDEO_TS", 19, Sector, true));
        Put(19, [.. Record(menuIsFilm ? "VTS_02_1.VOB;1" : "VTS_01_0.VOB;1", 20, menu.Length, false), .. Record("VTS_01_1.VOB;1", a, half, false), .. Record("VTS_01_2.VOB;1", b, film.Length - half, false)]);
        Put(20, menu); Put(a, film[..half]); Put(b, film[half..]);
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, disc);
        return p;
    }

    [Fact]
    public void DvdImage_IsReadWithoutItsMenu_AndMatchedWithASmallerVersion()
    {
        var film = Video(@"tmp\film.mp4", "testsrc2");
        string[] dvd = ["-vf", "scale=720:480,setsar=8/9", "-c:v", "mpeg2video", "-q:v", "4", "-f", "vob"];
        var iso = DiscImage(@"lib\wedding - DVD.iso", File.ReadAllBytes(Convert(Video(@"tmp\menu.mp4", "mandelbrot", seconds: 3), @"tmp\menu.vob", dvd)), File.ReadAllBytes(Convert(film, @"tmp\film.vob", dvd)));
        var wmv = Convert(film, @"src\wedding - low.wmv", "-vf", "scale=320:240,setsar=1", "-c:v", "wmv2", "-b:v", "500k");
        var i = Info(iso);
        Assert.Equal((720, 480, null), (i.Width, i.Height, i.Error));
        Assert.InRange(i.DurationSeconds!.Value, 7.7, 8.3);
        Assert.NotNull(Imaging.Load(iso, 300));
        var m = Match("src", "lib")[wmv];
        Assert.Equal((MatchLevel.CompressedCopy, MatchQuality.ExistingIsBetter), (m.Level, m.Quality));

        // Other disc images are simply not videos.
        var other = P(@"lib\program.iso");
        File.WriteAllBytes(other, new byte[60000]);
        Assert.NotNull(Info(other).Error);
        Assert.Null(Imaging.Load(other, 300));
    }
    [Theory]
    [InlineData("Eastern Standard Time", 1980, 4, 15, -5)] // US daylight saving then started on the last Sunday of April
    [InlineData("America/New_York", 1980, 4, 15, -5)]
    [InlineData("America/New_York", 1980, 5, 15, -4)]
    [InlineData("W. Europe Standard Time", 1979, 7, 1, 1)] // means Berlin; West Germany had no daylight saving from 1950 to 1979
    [InlineData("Europe/Zurich", 1980, 7, 1, 1)] // nor had Switzerland before 1981
    [InlineData("Europe/Zurich", 1985, 7, 1, 2)]
    [InlineData("Europe/London", 1970, 1, 15, 1)] // British Standard Time, all year round 1968 to 1971
    public void OldDates_GetTheOffsetOfTheirOwnDay(string zone, int y, int m, int d, int hours)
    {
        var z = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var t = new DateTime(y, m, d, 12, 0, 0);
        Assert.Equal(TimeSpan.FromHours(hours), Zones.Offset(z, t));
        Assert.Equal(t, Zones.FromUtc(Zones.ToUtc(t, z), z));
        // An hour that was skipped, and one that happened twice.
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.True(Zones.IsSkipped(ny, new DateTime(1980, 4, 27, 2, 30, 0)));
        Assert.False(Zones.IsSkipped(ny, new DateTime(1980, 4, 6, 2, 30, 0)));
        Assert.Equal(TimeSpan.FromHours(-5), Zones.Offset(ny, new DateTime(1980, 10, 26, 1, 30, 0)));
    }

    /// <summary>A ripped DVD: menus, and a film in several parts that only make sense together.</summary>
    string DvdFolder(string relative, string film, int parts = 3, string? second = null)
    {
        var dir = P(relative);
        Directory.CreateDirectory(dir);
        string[] dvd = ["-vf", "scale=720:480,setsar=8/9", "-c:v", "mpeg2video", "-q:v", "4", "-c:a", "ac3", "-f", "vob"];
        var menu = File.ReadAllBytes(Convert(Video(@"tmp\menu.mp4", "mandelbrot", seconds: 2), @"tmp\menu.vob", dvd));
        File.WriteAllBytes(Path.Combine(dir, "VIDEO_TS.VOB"), menu);
        foreach (var x in new[] { "VIDEO_TS.IFO", "VIDEO_TS.BUP", "VTS_01_0.IFO", "VTS_01_0.BUP" }) File.WriteAllBytes(Path.Combine(dir, x), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "VTS_01_0.VOB"), menu);
        var bytes = File.ReadAllBytes(Convert(film, @"tmp\film.vob", dvd));
        // Parts are cut at packs of 2048 bytes, as on a disc.
        int size = bytes.Length / 2048 / parts * 2048;
        for (int n = 0; n < parts; n++) File.WriteAllBytes(Path.Combine(dir, $"VTS_01_{n + 1}.VOB"), bytes[(n * size)..(n == parts - 1 ? bytes.Length : (n + 1) * size)]);
        if (second is not null) File.WriteAllBytes(Path.Combine(dir, "VTS_02_1.VOB"), File.ReadAllBytes(Convert(second, @"tmp\second.vob", dvd)));
        return dir;
    }

    string WithSound(string relative, string kind, int seconds = 8)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-y", "-f", "lavfi", "-i", $"{kind}=size=1280x720:rate=25", "-f", "lavfi", "-i", "sine=frequency=440", "-t", seconds.ToString(), "-c:v", "mpeg4", "-q:v", "3", "-c:a", "aac", p], default);
        Assert.True(code == 0, e);
        return p;
    }

    [Fact]
    public void RippedDvd_IsOneFilm_ThatMatchesAndBecomesOneVideo()
    {
        var film = WithSound(@"tmp\film.mp4", "testsrc2", 12);
        var dir = DvdFolder(@"lib\Recital 2019\VIDEO_TS", film);
        var first = Path.Combine(dir, "VTS_01_1.VOB");
        Assert.InRange(Info(first).DurationSeconds!.Value, 11.5, 12.5); // the whole film, not one part
        Assert.All(new[] { "VTS_01_2.VOB", "VTS_01_0.VOB", "VIDEO_TS.VOB" }, n => Assert.Null(Visual.Print(Scanner.Describe(Path.Combine(dir, n))!)));

        // A small version of the show is found, and the whole DVD is treated alike.
        var small = Convert(film, @"src\recital.mp4", "-vf", "scale=320:240", "-c:v", "mpeg4", "-q:v", "6", "-an");
        var m = new Matcher(Indexer).Match(Scanner.Files(P(@"lib"), true).ToList(), [Scanner.Describe(small)!]);
        Assert.Equal(Directory.GetFiles(dir).Length, m.Count);
        Assert.All(m.Values, x => Assert.Equal(MatchLevel.CompressedCopy, x.Level));
        Assert.Equal(MatchQuality.SourceIsBetter, m[first].Quality);

        // Upgrade makes one video of the film, beside the DVD's own folder, and leaves the DVD as it is.
        var before = Snapshot(P("lib"));
        var plan = Planner.Upgrade([dir], Rules);
        Assert.Contains(plan.Notes, n => n.Contains("menus are not carried over"));
        var r = Run(plan);
        Assert.All(r.Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        var made = P(@"lib\Recital 2019.mp4");
        Assert.True(File.Exists(made));
        Assert.Equal(before, Snapshot(P("lib")).Where(x => x.Key != "Recital 2019.mp4").ToDictionary());
        Assert.InRange(Info(made).DurationSeconds!.Value, 11.5, 12.5);
        Assert.Null(Containers.Compare(Dvd.Input(first)!, made, default));
        Assert.Contains(Catalog.Reviews(), x => PathRules.Same(x.Original, first) && PathRules.Same(x.Upgraded, made));
        // The DVD itself is now recognized as already upgraded.
        Assert.All(new Matcher(Indexer).Match(Scanner.Files(dir, true).ToList(), [Scanner.Describe(made)!]).Values, x => Assert.Equal(MatchLevel.SameDifferentTags, x.Level));
        // Deleting the original after the review means the whole DVD.
        Assert.Equal(Directory.GetFiles(dir).Order(), Dvd.FilesOf([first]).Order());
    }

    [Fact]
    public void DvdWithTwoFilms_TakesOnlyTheChosenOne_AndKeepsTheOtherWhole()
    {
        var dir = DvdFolder(@"lib\Show", WithSound(@"tmp\a.mp4", "testsrc2"), 2, WithSound(@"tmp\b.mp4", "smptebars", 4));
        var films = Planner.DvdFilms([dir]);
        Assert.Equal([1, 2], films.Select(f => f.Film.Number));
        Assert.InRange(films[0].Seconds!.Value, 7.5, 8.5);
        var r = Run(Planner.Upgrade([dir], Rules, [films[1].Film]));
        Assert.All(r.Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.True(File.Exists(P(@"lib\Show - film 2.mp4")));
        Assert.False(File.Exists(P(@"lib\Show - film 1.mp4")));
        // Only the second film's own files would go; menus and the first film stay.
        Assert.Equal([Path.Combine(dir, "VTS_02_1.VOB")], Dvd.FilesOf([films[1].Film.Path]));
        // Deleting part of a DVD warns.
        Assert.Contains(Planner.Delete([Path.Combine(dir, "VTS_01_2.VOB")], Rules).Notes, n => n.Contains("parts of a DVD"));
    }

    [Fact]
    public void DvdImage_WithTwoFilms_GivesEachItsOwnVideo()
    {
        string[] dvd = ["-vf", "scale=720:480,setsar=8/9", "-c:v", "mpeg2video", "-q:v", "4", "-c:a", "ac3", "-f", "vob"];
        var iso = DiscImage(@"lib\party.iso", File.ReadAllBytes(Convert(WithSound(@"tmp\b.mp4", "smptebars", 4), @"tmp\b.vob", dvd)), File.ReadAllBytes(Convert(WithSound(@"tmp\a.mp4", "testsrc2"), @"tmp\a.vob", dvd)), menuIsFilm: true);
        var films = Planner.DvdFilms([iso]);
        Assert.Equal(2, films.Count);
        var r = Run(Planner.Upgrade([iso], Rules, films.Select(f => f.Film).ToList()));
        Assert.All(r.Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.InRange(Info(P(@"lib\party - film 1.mp4")).DurationSeconds!.Value, 7.5, 8.5);
        Assert.InRange(Info(P(@"lib\party - film 2.mp4")).DurationSeconds!.Value, 3.5, 4.5);
    }
    // ---- damage ----

    [Theory]
    [InlineData("a.jpg")] [InlineData("a.png")] [InlineData("a.tif")] [InlineData("a.heic")] [InlineData("a.mp4")]
    public void CutOffFiles_AreFlagged_AndCompleteOnesAreNot(string name)
    {
        var f = Path.GetExtension(name) switch
        {
            ".jpg" => Photo("d/" + name, 4, T), ".tif" => Tiff("d/" + name, 4), ".heic" => Put("d/" + name, Heic), ".mp4" => Video("d/" + name, "testsrc2"), _ => Png("d/" + name)
        };
        Assert.Null(Info(f).Damage);
        var all = File.ReadAllBytes(f);
        foreach (var part in new[] { 0.3, 0.6, 0.97 })
        {
            File.WriteAllBytes(f, all[..(int)(all.Length * part)]);
            Assert.NotNull(Info(f).Damage);
        }
        // The rest filled with zeros, as after a failed download.
        if (name.EndsWith("jpg")) { var z = new byte[all.Length]; all.AsSpan(0, all.Length / 2).CopyTo(z); File.WriteAllBytes(f, z); Assert.NotNull(Info(f).Damage); }
    }

    string Png(string relative)
    {
        var p = P(relative);
        var src = Imaging.Load(Photo("tmp/p.jpg", 5, T), 500)!;
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var o = File.Create(p);
        enc.Save(o);
        return p;
    }

    [Fact]
    public void PhotoWithSomethingAddedBehindIt_IsNotCalledDamaged()
    {
        var f = Photo("d/motion.jpg", 4, T);
        var extra = new byte[300_000];
        using (var s = File.Open(f, FileMode.Append)) s.Write(extra);
        Assert.Null(Info(f).Damage);
    }

    [Fact]
    public void DamagedCopy_IsNeverSuggestedAsTheBest()
    {
        var good = Photo(@"lib\IMG_1.jpg", 4, T, width: 1200, height: 900);
        var bad = Photo(@"lib\x\IMG_1.jpg", 4, T, width: 1600, height: 1200);
        var all = File.ReadAllBytes(bad);
        File.WriteAllBytes(bad, all[..(int)(all.Length * 0.95)]);
        var g = Assert.Single(new DuplicateFinder(Indexer).Find(Scanner.Files(P("lib"), true).ToList(), true));
        log.WriteLine(g.Evidence);
        Assert.Equal(good, g.SuggestedBest.Path);
        Assert.Contains("DAMAGED", g.Evidence);
        Dir("to");
        Assert.Contains(Planner.Transfer([bad], P("to"), false, Rules).Warnings, w => w.Contains("damaged", StringComparison.Ordinal));
    }

    // ---- the drive ----

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(4096)] [InlineData(1048576)] [InlineData(3_500_017)]
    public void ReadingFromTheDrive_GivesTheSameHash(int size)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        Dir("d");
        File.WriteAllBytes(P("d/f.bin"), data);
        Assert.Equal(Hashing.Sha256(P("d/f.bin")), Integrity.Sha256FromDrive(P("d/f.bin")));
    }

    // ---- HEIC and TIFF ----

    [Fact]
    public void JpegNamedHeic_IsHashedCheckedEditedAndUndone()
    {
        Dir("lib");
        var f = P(@"lib\7279.heic");
        File.Move(Photo(@"tmp\a.jpg", 1, T), f);
        Assert.Equal(".jpg", FileTypes.TrueExtension(f));
        Assert.Equal(".heic", FileTypes.TrueExtension(Put(@"tmp\real.heic", Heic)));
        var (sha, picture) = (Hashing.Sha256(f), Hashing.ImageData(f));
        Assert.NotNull(picture);
        AllDone(Run(Planner.Edit([f], Tags((TagField.Title, "Beach")), Rules)));
        Assert.Equal(("Beach", picture), (Info(f).Title, Hashing.ImageData(f)));
        Assert.Equal([f], Directory.GetFiles(P("lib")));
        Photo(@"src\a.jpg", 1, T);
        Assert.Equal(MatchLevel.SameDifferentTags, Match("src", "lib").Single().Value.Level);
        Undo();
        Assert.Equal(sha, Hashing.Sha256(f));
        var bytes = File.ReadAllBytes(f);
        File.WriteAllBytes(f, bytes[..(bytes.Length / 2)]);
        Assert.NotNull(Integrity.Damage(f));
    }

    /// <summary>Windows already turns these upright, so the size is given as seen and nothing is left to turn.</summary>
    [HeicFact]
    public void SidewaysHeic_IsTurnedOnlyOnce()
    {
        var f = Put(@"lib\a.heic", Path.Combine(AppContext.BaseDirectory, "Data", "sideways.heic"));
        var r = Info(f);
        Assert.True(r.Height > r.Width && r.Orientation == 1, $"{r.Width}x{r.Height}, orientation {r.Orientation}");
        var seen = Imaging.Load(f, 512, r.Orientation)!;
        Assert.True(seen.PixelHeight > seen.PixelWidth);
    }

    [Fact]
    public void Heic_IsReadEditedMatchedAndUndone()
    {
        var f = Put(@"lib\a.heic", Heic);
        var r = Info(f);
        Assert.Null(r.Error);
        if (!HeicFactAttribute.NoHeicSupport) Assert.True(r.Width > 0);
        var (sha, picture) = (Hashing.Sha256(f), Hashing.ImageData(f));
        Assert.NotNull(picture);
        Assert.Equal(64, Tools.ExifTool.DataHash(f)?.Length);
        AllDone(Run(Planner.Edit([f], Tags((TagField.Title, "Beach"), (TagField.Gps, "48.2, 16.37")), Rules)));
        AllDone(Run(Planner.Edit([f], new() { Date = DateMode.Set, When = T, ReplaceExisting = true, AddKeywords = ["sea"] }, Rules)));
        Assert.Equal((T, 48.2), (Info(f).Taken!.Value, Math.Round(Info(f).Latitude!.Value, 3)));
        Assert.NotEqual(sha, Hashing.Sha256(f));
        Assert.Equal(picture, Hashing.ImageData(f));
        Put(@"src\other name.heic", Heic);
        Assert.Equal(MatchLevel.SameDifferentTags, Match("src", "lib").Single().Value.Level);
        Undo(); Undo();
        Assert.Equal(sha, Hashing.Sha256(f));
    }

    [Theory]
    [InlineData(TiffCompressOption.None)] [InlineData(TiffCompressOption.Lzw)] [InlineData(TiffCompressOption.Zip)]
    public void Tiff_StillMatchesExactlyAfterATagEdit(TiffCompressOption how)
    {
        var f = Tiff(@"lib\scan.tif", 6, how);
        var picture = Hashing.ImageData(f);
        Assert.NotNull(picture);
        Put(@"src\old.tif", f);
        AllDone(Run(Planner.Edit([f], Tags((TagField.Title, "Grandfather"), (TagField.Caption, new string('x', 5000))), Rules)));
        Assert.Equal(picture, Hashing.ImageData(f));
        Assert.Equal(MatchLevel.SameDifferentTags, Match("src", "lib").Single().Value.Level);
        Assert.NotEqual(picture, Hashing.ImageData(Tiff(@"lib\other.tif", 7, how)));
    }

    // ---- strictness ----

    [Theory]
    [InlineData(Strictness.Strict)] [InlineData(Strictness.Loose)]
    public void NoStrictness_ConfusesNeighboringShotsOrDifferentPictures(Strictness s)
    {
        Indexer.Strictness = s;
        for (int n = 1; n <= 10; n++)
        {
            Photo($@"lib\DSC_{n}.jpg", n, T.AddMinutes(n));
            Compress(Photo($@"tmp\n_{n}.jpg", n, T.AddMinutes(n), shot: 1), $@"src\google_{n}.jpg", 1000, 75, n % 2 == 0);
            Photo($@"src\IMG_{n}.jpg", n + 200, T.AddMinutes(n), width: 1200, height: 900, quality: 80);
        }
        var m = Match("src", "lib");
        foreach (var (f, r) in m) log.WriteLine($"{Path.GetFileName(f)} {r.Level} {r.Evidence}");
        Assert.DoesNotContain(m.Values, r => r.Level >= MatchLevel.CompressedCopy);
    }

    [Theory]
    [InlineData(Strictness.Strict, 1000, 80)] [InlineData(Strictness.Loose, 600, 50)]
    public void EveryStrictness_FindsOrdinaryCopies(Strictness s, int width, int quality)
    {
        Indexer.Strictness = s;
        for (int n = 1; n <= 6; n++) Compress(Photo($@"lib\DSC_{n}.jpg", n, T.AddMinutes(n)), $@"src\DSC_{n}.jpg", width, quality, true);
        var m = Match("src", "lib");
        foreach (var (f, r) in m) log.WriteLine($"{Path.GetFileName(f)} {r.Level} {r.Evidence}");
        Assert.Equal(6, m.Values.Count(r => r.Level == MatchLevel.CompressedCopy));
    }

    /// <summary>A smaller copy whose picture itself was turned, as some programs do when printing, with no note of it.</summary>
    string TurnedCopy(string photo, string relative, int quarters)
    {
        var to = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        var enc = new JpegBitmapEncoder { QualityLevel = 80 };
        enc.Frames.Add(BitmapFrame.Create(new TransformedBitmap(Imaging.Load(photo, 900)!, new RotateTransform(quarters * 90))));
        using var f = File.Create(to);
        enc.Save(f);
        return to;
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void TurnedCopies_AreFound_AndNeighborsAreNot(int quarters)
    {
        for (int n = 1; n <= 6; n++)
        {
            TurnedCopy(Photo($@"lib\DSC_{n}.jpg", n, T.AddMinutes(n)), $@"src\print_{n}.jpg", quarters);
            TurnedCopy(Photo($@"tmp\n_{n}.jpg", n, T.AddMinutes(n), shot: 1), $@"near\print_{n}.jpg", quarters);
        }
        var m = Match("src", "lib");
        for (int n = 1; n <= 6; n++)
        {
            var r = m[P($@"src\print_{n}.jpg")];
            log.WriteLine($"{n} {r.Level} {r.Evidence}");
            Assert.Equal((MatchLevel.CompressedCopy, $"DSC_{n}.jpg"), (r.Level, Path.GetFileName(r.Existing.Path)));
        }
        Assert.DoesNotContain(Match("near", "lib").Values, r => r.Level >= MatchLevel.CompressedCopy);
        // An upright and a turned copy of one photo are copies of each other, not rivals.
        Compress(P(@"lib\DSC_1.jpg"), @"src\small_1.jpg", 800, 80, false);
        m = Match("src", "lib");
        Assert.Equal(MatchLevel.CompressedCopy, m[P(@"src\small_1.jpg")].Level);
        Assert.Equal(MatchLevel.CompressedCopy, m[P(@"src\print_1.jpg")].Level);
    }

    // ---- videos ----

    /// <summary>A camera slowly passing over photo-like scenes, two seconds each.</summary>
    string Film(string relative, DateTime? utc, int quality, params int[] scenes)
    {
        bool still = scenes.Distinct().Count() == 1;
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var args = new List<string> { "-v", "error" };
        foreach (var s in scenes) args.AddRange(["-loop", "1", "-framerate", "25", "-t", "2", "-i", Photo($"tmp/s{s}.jpg", s, null, width: 1280, height: 720)]);
        args.AddRange(["-filter_complex", string.Concat(scenes.Select((_, n) => $"[{n}:v]format=yuv420p[v{n}];")) + string.Concat(scenes.Select((_, n) => $"[v{n}]")) + $"concat=n={scenes.Length}:v=1,scroll=horizontal={(still ? 0 : 0.002).ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            "-c:v", "mpeg4", "-q:v", $"{quality}"]);
        if (utc is { } t) args.AddRange(["-metadata", $"creation_time={t:yyyy-MM-ddTHH:mm:ssZ}"]);
        var (code, _, e) = Tools.Run("ffmpeg", [.. args, p], default);
        Assert.True(code == 0, e);
        return p;
    }

    Dictionary<string, MatchResult> MatchVideos()
    {
        var m = Match("src", "lib");
        foreach (var (f, r) in m) log.WriteLine($"{Path.GetFileName(f)} -> {Path.GetFileName(r.Existing.Path)} {r.Level} {r.Evidence}");
        return m;
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void SmallerVideo_IsConfirmedByItsMoments(bool dated)
    {
        var big = Film(@"lib\MOV_1.mp4", T, 3, 1, 2, 3, 4);
        Film(@"lib\MOV_2.mp4", T.AddHours(30), 3, 5, 6, 7, 8);
        var small = Smaller(big, @"src\video.mp4", dated);
        var r = MatchVideos()[small];
        Assert.Equal((MatchLevel.CompressedCopy, big, MatchQuality.ExistingIsBetter), (r.Level, r.Existing.Path, r.Quality));
        var again = Scanner.Describe(small)!;
        Indexer.Catalog.Load(again);
        Assert.NotNull(again.Visual?.Frames); // not worked out again next time
        // Within one folder as well.
        File.Copy(small, P(@"lib\small.mp4"));
        Assert.Equal(big, Assert.Single(new DuplicateFinder(Indexer).Find(Scanner.Files(P("lib"), true).ToList(), true)).SuggestedBest.Path);
    }

    [Fact]
    public void UprightPhoneVideo_StoredSideways_MatchesItsUprightCopy()
    {
        // Phones store the picture lying on its side with a note to turn it. Online services turn the picture itself.
        var lying = Film(@"tmp\lying.mp4", T, 3, 1, 2, 3, 4);
        var phone = P(@"lib\PXL_1.mp4");
        Dir("lib"); Dir("src");
        var (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-display_rotation", "90", "-i", lying, "-c", "copy", "-map_metadata", "0", phone], default);
        Assert.True(code == 0, e);
        var copy = P(@"src\PXL_1.mp4");
        (code, _, e) = Tools.Run("ffmpeg", ["-v", "error", "-i", phone, "-vf", "scale=360:640", "-c:v", "mpeg4", "-q:v", "9", "-map_metadata", "0", copy], default);
        Assert.True(code == 0, e);
        Assert.Equal((720, 1280), (Info(phone).Width, Info(phone).Height));
        Assert.Equal((360, 640), (Info(copy).Width, Info(copy).Height));
        Assert.Equal(MatchLevel.CompressedCopy, MatchVideos()[copy].Level);
    }

    [Fact]
    public void VideosThatDifferPartway_OrInDate_AreNotConfirmed()
    {
        Film(@"lib\1.mp4", T, 3, 1, 2, 3, 4);
        Film(@"src\otherend.mp4", T, 3, 1, 2, 3, 9);
        Film(@"src\otherend nodate.mp4", null, 3, 1, 2, 3, 9);
        Film(@"src\otherday.mp4", T.AddDays(40).AddSeconds(13), 9, 1, 2, 3, 4);
        Film(@"src\unrelated.mp4", T, 3, 11, 12, 13, 14);
        var m = MatchVideos();
        Assert.DoesNotContain(m.Values, r => r.Level >= MatchLevel.CompressedCopy);
        Assert.False(m.ContainsKey(P(@"src\unrelated.mp4")));
    }

    [Fact]
    public void StillVideosWithoutADate_ArePossibleMatchesOnly()
    {
        // As from a camera on a tripod: nothing in it tells one recording from the next.
        Film(@"lib\1.mp4", T, 3, 1, 1, 1);
        Film(@"src\1.mp4", null, 9, 1, 1, 1);
        Assert.Equal(MatchLevel.Possible, Assert.Single(MatchVideos()).Value.Level);
    }
    // ---- adding missing tags ----

    (string Incoming, string Existing) PairWithTags(string lib = "lib")
    {
        var have = Photo($@"{lib}\IMG_1.jpg", 3, null, null);
        var more = Photo(@"src\IMG_1.jpg", 3, T, "TestCam X1");
        AllDone(Run(Planner.Edit([more], Tags((TagField.Gps, "48.2, 16.37"), (TagField.Caption, "At the lake")) with { AddKeywords = ["summer"] }, Rules)));
        AllDone(Run(Planner.Edit([have], Tags((TagField.Title, "My own title")) with { AddKeywords = ["family"] }, Rules)));
        return (more, have);
    }

    [Fact]
    public void MissingTags_GoToTheExistingCopy_WhichKeepsItsOwn()
    {
        var (more, have) = PairWithTags();
        Catalog.SetMark(P("lib"), FolderMark.Collection, true);
        var (before, left, picture) = (Hashing.Sha256(have), Hashing.Sha256(more), Hashing.ImageData(have));
        var plan = Planner.Transfer([more], P("lib"), true, Rules);
        var item = Assert.Single(plan.Items);
        Assert.Equal(MatchGroup.DifferentTags, item.Group);
        Assert.NotNull(item.Gift);
        plan.Choices[MatchGroup.DifferentTags] = GroupChoice.Custom;
        Assert.False(plan.Recalculate().CanConfirm);
        item.Choice = ItemChoice.AddTags;
        plan.Recalculate();
        Assert.False(plan.CanConfirm); // changes a photo in the collection
        Assert.Equal((0, 1), (plan.FilesChanged, plan.CopiesTagged));
        plan.CollectionWarningWaived = true;
        AllDone(Run(plan.Recalculate()));
        var t = State(have);
        Assert.Equal("My own title", t.Value(TagField.Title));
        Assert.Equal("At the lake", t.Value(TagField.Caption));
        Assert.Equal(["family", "summer"], t.Keywords.Order());
        Assert.Equal((T, true), (Info(have).Taken!.Value, Info(have).HasGps));
        Assert.Equal(picture, Hashing.ImageData(have));
        Assert.Equal(left, Hashing.Sha256(more)); // stays where it is, unchanged
        Undo();
        Assert.Equal(before, Hashing.Sha256(have));
    }

    [Fact]
    public void MissingTags_RespectProtection_AndOneCopyIsOnlyChangedOnce()
    {
        var (more, have) = PairWithTags();
        var second = Put(@"src\again.jpg", more);
        var plan = Planner.Transfer([more, second], P("lib"), false, Rules);
        plan.Choices[MatchGroup.DifferentTags] = GroupChoice.Custom;
        foreach (var i in plan.Items) i.Choice = ItemChoice.AddTags;
        plan.Recalculate();
        Assert.Equal((1, 1), (plan.CopiesTagged, plan.Count(Outcome.Blocked)));
        Catalog.SetMark(P("lib"), FolderMark.Protected, true);
        var other = Dir("other");
        var p2 = Planner.AddMissingTags([more], have, Rules);
        Assert.Equal(1, p2.Count(Outcome.Blocked));
        Catalog.SetMark(P("lib"), FolderMark.Protected, false);
        AllDone(Run(Planner.AddMissingTags([more, second], have, Rules)));
        Assert.True(Info(have).HasGps);
        Assert.Equal(1, Planner.AddMissingTags([more], have, Rules).Count(Outcome.NoChange));
    }

    // ---- any tag ----

    [Fact]
    public void AnyTag_CanBeChangedAddedAndRemoved()
    {
        var f = Photo("a/x.jpg", 1, T);
        var before = Hashing.Sha256(f);
        AllDone(Run(Planner.Edit([f], new() { Raw = new() { ["ExifIFD:UserComment"] = "scanned; by Mike", ["XMP-dc:Source"] = "Album 3", ["ExifIFD:FocalLength"] = "52.5", ["IFD0:Orientation"] = "6" } }, Rules)));
        var t = State(f);
        Assert.Equal(("scanned; by Mike", "Album 3", "52.5", "6"), (t.Raw("ExifIFD:UserComment"), t.Raw("XMP-dc:Source"), t.Raw("ExifIFD:FocalLength"), t.Raw("IFD0:Orientation")));
        AllDone(Run(Planner.Edit([f], new() { Raw = new() { ["XMP-dc:Source"] = "" } }, Rules)));
        Assert.Null(State(f).Raw("XMP-dc:Source"));
        Assert.Equal("scanned; by Mike", State(f).Raw("ExifIFD:UserComment"));
        Assert.Equal(1, Planner.Edit([f], new() { Raw = new() { ["ExifIFD:UserComment"] = "new" } }, Rules).Count(Outcome.NoChange)); // only empty ones by default
        Undo(); Undo();
        Assert.Equal(before, Hashing.Sha256(f));
    }

    [Theory]
    [InlineData("System:FileName")] [InlineData("File:FileName")] [InlineData("FileName")] [InlineData("-o")] [InlineData("IFD0:StripOffsets")] [InlineData("IFD0:Compression")] [InlineData("XMP-fpc:DateConfirmed")]
    [InlineData("ExifIFD:DateTimeOriginal")] [InlineData("XMP-dc:Title")] [InlineData("XMP-dc:NoSuchTagAtAll")] [InlineData("XMP-dc:Source<")] [InlineData("XMP-dc:all")] [InlineData("IPTC:all")] [InlineData("IFD0:*")]
    public void TagsThatCouldHarmTheFile_AreRefused(string tag)
    {
        Assert.NotNull(TagMap.RawProblem(tag));
        var f = Photo("a/x.jpg", 1, T);
        var before = Snapshot(P("a"));
        Assert.Throws<InvalidOperationException>(() => Planner.Edit([f], new() { Raw = new() { [tag] = "x" } }, Rules));
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Fact]
    public void ATagTheFormatCannotHold_IsListed()
    {
        var (a, v) = (Photo("a/x.jpg", 1, T), Video("a/v.mp4", "testsrc2", seconds: 1));
        var plan = Planner.Edit([a, v], new() { Raw = new() { ["ExifIFD:UserComment"] = "note" } }, Rules);
        Assert.Equal((1, 1), (plan.Count(Outcome.Proceed), plan.Count(Outcome.NoChange)));
        Assert.Contains("cannot be stored", plan.Items.Single(i => i.Source.Path == v).Reason);
    }

    // ---- camcorder folders ----

    [Fact]
    public void SortRenameAndFlatten_WarnInsideACamcorderFolder()
    {
        var f = Text(@"card\PRIVATE\AVCHD\BDMV\STREAM\00001.MTS", "x");
        foreach (var plan in new[] { Planner.Sort([f], null, new([SortKey.Type]), true, Rules), Planner.Rename([f], new("{name}_x"), Rules), Planner.Flatten([P(@"card\PRIVATE")], null, true, Rules) })
            Assert.Contains(plan.Warnings, w => w.Contains("AVCHD", StringComparison.Ordinal));
        Assert.DoesNotContain(Planner.Rename([Photo("a/x.jpg", 1, T)], new("{name}_x"), Rules).Warnings, w => w.Contains("AVCHD", StringComparison.Ordinal));
    }

    // ---- differences ----

    static BitmapSource Load(string f) => Imaging.Load(f, 1600)!;

    static bool Marked(PictureDifference d, double u, double v)
    {
        var px = new byte[4];
        d.Overlay.CopyPixels(new Int32Rect((int)(u * d.Overlay.PixelWidth), (int)(v * d.Overlay.PixelHeight), 1, 1), px, 4, 0);
        return px[3] > 0;
    }

    /// <summary>The same shot with something painted over it, shifted, turned a little and exposed differently.</summary>
    static BitmapSource Altered(BitmapSource src, double dx, double dy, double angle, double light, params (Rect Area, Color Color)[] paint)
    {
        var v = new DrawingVisual();
        using (var d = v.RenderOpen())
        {
            d.DrawRectangle(Brushes.Gray, null, new(0, 0, src.PixelWidth, src.PixelHeight));
            d.PushTransform(new TranslateTransform(dx, dy));
            d.PushTransform(new RotateTransform(angle, src.PixelWidth / 2.0, src.PixelHeight / 2.0));
            d.DrawImage(src, new(0, 0, src.PixelWidth, src.PixelHeight));
            foreach (var (r, c) in paint) d.DrawEllipse(new SolidColorBrush(c), null, new(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
            d.Pop(); d.Pop();
            if (light != 0) d.DrawRectangle(new SolidColorBrush(light > 0 ? Color.FromScRgb((float)light, 1, 1, 1) : Color.FromScRgb((float)-light, 0, 0, 0)), null, new(0, 0, src.PixelWidth, src.PixelHeight));
        }
        var t = new RenderTargetBitmap(src.PixelWidth, src.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        t.Render(v);
        t.Freeze();
        return t;
    }

    [Theory]
    [InlineData(1)] [InlineData(5)] [InlineData(9)]
    public void CompressedCopy_ShowsNoDifferences(int scene)
    {
        var a = Photo("a/x.jpg", scene, T);
        foreach (var (wi, q) in new[] { (1600, 40), (1200, 75), (600, 70) }) Assert.Equal(0, Difference.Find(Load(a), Load(Compress(a, $"a/z{wi}.jpg", wi, q, true))).Areas);
        var d = Difference.Find(Load(a), Load(Compress(a, "a/y.jpg", 900, 60, true)));
        log.WriteLine($"{d.Areas} areas, {d.Share:P2}");
        Assert.Equal(0, d.Areas);
        Assert.False(d.Shifted);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(6)]
    public void SmallChanges_AreFound_DespiteCameraMovementAndExposure(int scene)
    {
        var a = Load(Photo("a/x.jpg", scene, T));
        // Two small "eyes" and a larger "hand", in a picture of 1600 x 1200 that also moved, turned and got darker.
        var b = Altered(a, 22, -15, 0.8, -0.15, (new(400, 500, 34, 16), Colors.SaddleBrown), (new(470, 500, 34, 16), Colors.SaddleBrown), (new(1100, 700, 110, 90), Colors.PeachPuff));
        var d = Difference.Find(a, b);
        log.WriteLine($"{d.Areas} areas, {d.Share:P2}, {d.SecondToFirst}");
        Assert.True(d.Shifted);
        Assert.True(Marked(d, 417 / 1600.0, 508 / 1200.0), "left eye");
        Assert.True(Marked(d, 487 / 1600.0, 508 / 1200.0), "right eye");
        Assert.True(Marked(d, 1155 / 1600.0, 745 / 1200.0), "hand");
        Assert.InRange(d.Share, 0.001, 0.05); // and hardly anything else
        // The second picture really lines up with the first.
        var p = d.SecondToFirst.Transform(new Point(0.5 + 22 / 1600.0, 0.5 - 15 / 1200.0));
        Assert.InRange(Math.Abs(p.X - 0.5) + Math.Abs(p.Y - 0.5), 0, 0.003);
    }

    [Fact]
    public void DifferentPictures_AreCalledThat_NotEqual()
    {
        for (int s = 1; s <= 6; s++)
        {
            var d = Difference.Find(Load(Photo($"a/{s}a.jpg", s, T)), Load(Photo($"a/{s}b.jpg", s + 20, T)));
            log.WriteLine($"{s}: same scene {d.SameScene}, {d.Areas} areas, {d.Share:P1}, {d.SecondToFirst}");
            Assert.False(d.SameScene);
            Assert.True(Difference.Find(Load(P($"a/{s}a.jpg")), Load(P($"a/{s}a.jpg"))).SameScene);
        }
    }

    [Fact]
    public void BurstShot_MarksTheObjectThatMoved()
    {
        for (int s = 1; s <= 6; s++)
        {
            var d = Difference.Find(Load(Photo($"a/{s}a.jpg", s, T)), Load(Photo($"a/{s}b.jpg", s, T, shot: 1)));
            log.WriteLine($"{s}: {d.Areas} areas, {d.Share:P2}");
            Assert.InRange(d.Areas, 1, 12);
            Assert.InRange(d.Share, 0.002, 0.12);
        }
    }

    // ---- export and import ----

    [Fact]
    public void Export_CarriesMarksIgnoredPresetsAndUndoToAnotherPlace()
    {
        var f = Photo("a/x.jpg", 1, T);
        var before = Hashing.Sha256(f);
        AllDone(Run(Planner.Edit([f], Tags((TagField.Title, "New")), Rules)));
        Catalog.SetMark(P("a"), FolderMark.Collection, true);
        Catalog.Ignore(["x", "y"], "two copies");
        var one = new StateStore(P("state"));
        one.Export(Catalog, new() { SortPresets = [new("Trips", ["Year", "City"], "MM", true)] }, P("settings.zip"));
        one.Export(Catalog, new() { SortPresets = [new("Trips", ["Year", "City"], "MM", true)] }, P("settings.zip")); // again, over the old file

        var two = new StateStore(Dir("state2"));
        using (var c = new Catalog(two.CatalogPath)) c.SetMark(P("b"), FolderMark.Protected, true);
        two.Save(new() { FontSize = 20 });
        two.PrepareImport(P("settings.zip"));
        Assert.Equal(20, two.Load().FontSize); // nothing changes until the next start
        Assert.True(two.ApplyImport());
        Assert.False(two.ApplyImport());
        Assert.Equal("Trips", two.Load().SortPresets.Single().Name);
        using (var c = new Catalog(two.CatalogPath))
        {
            Assert.Equal(P("a"), c.Marks().Single().Path);
            Assert.Equal("two copies", c.Ignored().Single().Label);
            var x = new Executor(c, Trash);
            var plan = x.PlanUndo(x.NextToUndo()!, c.Rules());
            plan.CollectionWarningWaived = true;
            AllDone(x.Run(plan.Confirm()));
            Assert.Equal(before, Hashing.Sha256(f));
        }
        Assert.Single(Directory.GetFiles(Directory.GetDirectories(two.BackupFolder, "before-import-*").Single(), "catalog.db"));
    }

    [Fact]
    public void Import_RefusesOtherFiles()
    {
        var s = new StateStore(Dir("state2"));
        Text("junk.zip", "not a zip");
        using (var z = System.IO.Compression.ZipFile.Open(P("other.zip"), System.IO.Compression.ZipArchiveMode.Create))
        { using var w = new StreamWriter(z.CreateEntry("../../evil.txt").Open()); w.Write("x"); }
        using (var z = System.IO.Compression.ZipFile.Open(P("bad.zip"), System.IO.Compression.ZipArchiveMode.Create))
            foreach (var n in new[] { "catalog.db", "state.json" }) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write("{}"); }
        foreach (var n in new[] { "junk.zip", "other.zip", "bad.zip" }) Assert.Throws<InvalidOperationException>(() => s.PrepareImport(P(n)));
        Assert.False(s.ApplyImport());
        Assert.False(File.Exists(P("evil.txt")));
    }
}
