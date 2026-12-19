using System.Net.Http;
using PhotoConsolidator.Core;
using Xunit;

namespace PhotoConsolidator.Tests;

public sealed class GeoTests : Fixture
{
    public GeoTests() => Geo.Metric = true;

    static readonly DateTime T = new(2019, 7, 4, 12, 0, 0);
    const double ZhLat = 47.3769, ZhLon = 8.5417, NyLat = 40.7549, NyLon = -73.984;

    static FileRecord At(string name, double? lat, double? lon, double hours = 0, bool timed = true) => new()
    {
        Path = @"C:\x\" + name, Kind = MediaKind.Photo,
        Info = new MediaInfo { Latitude = lat, Longitude = lon, Taken = T.AddHours(hours), TakenFrom = timed ? DateSource.Embedded : DateSource.FileModified, LowConfidenceDate = !timed }
    };

    [Theory]
    [InlineData(NyLat, NyLon, "New York City", "New York", "United States")]
    [InlineData(ZhLat, ZhLon, "Zürich", "Zurich", "Switzerland")]
    [InlineData(-33.8568, 151.2153, "Sydney", "New South Wales", "Australia")]
    [InlineData(43.6591, -70.2568, "Portland", "Maine", "United States")]
    public void Places_NamesTheTown(double lat, double lon, string city, string state, string country)
    {
        var p = Places.Near(lat, lon)!;
        Assert.Equal((city, state, country), (p.City, p.State, p.Country));
    }

    [Fact]
    public void Places_AtSea_HasNoName_AndSearchFindsTowns()
    {
        Assert.Null(Places.Near(-40, -120));
        Assert.Null(Places.Near(0, 0));
        Assert.Equal("Zürich", Places.Search("zurich")[0].City);
        Assert.Equal("Maine", Places.Search("Portland, Maine")[0].State);
        Assert.Empty(Places.Search("x"));
    }

    [Fact]
    public void Outliers_FindsImpossibleTravel_ButAllowsFlights()
    {
        var trip = Enumerable.Range(0, 10).Select(i => At($"a{i}.jpg", ZhLat + i * 0.001, ZhLon, i * 0.2)).ToList();
        var bad = At("bad.jpg", NyLat, NyLon, 0.9);
        var flight = Enumerable.Range(0, 10).Select(i => At($"b{i}.jpg", NyLat, NyLon, 12 + i * 0.2));
        var flags = Geo.FindOutliers([.. trip, bad, .. flight]);
        Assert.Equal([bad], flags.Select(f => f.File));
        Assert.Contains("km away", flags[0].Reason);
    }

    [Fact]
    public void Outliers_AtTheStart_AndFarFromTheRest_AndInvalid()
    {
        var group = Enumerable.Range(0, 12).Select(i => At($"a{i}.jpg", ZhLat, ZhLon + i * 0.01, 1 + i * 0.1)).ToList();
        var first = At("first.jpg", NyLat, NyLon, 0.5);
        var undated = At("undated.jpg", NyLat, NyLon, 0, timed: false);
        var zero = new FileRecord { Path = @"C:\x\zero.jpg", Kind = MediaKind.Photo, Info = new MediaInfo { GpsProblem = "Coordinates are 0, 0" } };
        var flags = Geo.FindOutliers([.. group, first, undated, zero]);
        Assert.Equal(new[] { first, undated, zero }.OrderBy(f => f.Path), flags.Select(f => f.File).OrderBy(f => f.Path));
        Assert.Contains("from most of the others", flags.Single(f => f.File == undated).Reason);
    }

    [Fact]
    public void Suggest_UsesTheNearestInTime_WithinTheLimit()
    {
        var phone = new[] { At("p1.jpg", 1, 1, 0), At("p2.jpg", 2, 2, 1) };
        var cam = new[] { At("c1.jpg", null, null, 0.9), At("c2.jpg", null, null, 5), At("c3.jpg", null, null, 0.1, timed: false) };
        var s = Geo.Suggest(cam, phone, TimeSpan.FromMinutes(30));
        Assert.Equal((cam[0], phone[1]), (s.Single().File, s.Single().From));
    }

    [Fact]
    public void MapView_RoundTrips_Zooms_Fits_AndCrossesTheDateLine()
    {
        var v = new MapView();
        v.Resize(700, 500);
        v.Center(ZhLat, ZhLon, 12);
        var (x, y) = v.ToScreen(47.4, 8.6);
        var (la, lo) = v.ToPlace(x, y);
        Assert.Equal((47.4, 8.6), (Math.Round(la, 6), Math.Round(lo, 6)));
        v.ZoomAt(x, y, 2);
        var after = v.ToScreen(47.4, 8.6);
        Assert.True(Math.Abs(after.X - x) < 0.01 && Math.Abs(after.Y - y) < 0.01);
        v.Fit([(-17.8, 178), (-13.8, -172)]); // Fiji and Samoa
        Assert.True(v.Zoom >= 5 && Math.Abs(v.Longitude) > 170);
        Assert.InRange(v.ToScreen(-17.8, 178).X, 0, 700);
        Assert.InRange(v.ToScreen(-13.8, -172).X, 0, 700);
        // A circle of 10 km ends where a point 10 km to the east is.
        v.Center(ZhLat, ZhLon, 11);
        double lon10 = ZhLon + 10 / (111.195 * Math.Cos(ZhLat * Math.PI / 180));
        Assert.Equal(10, Geo.Km(ZhLat, ZhLon, ZhLat, lon10), 1);
        Assert.Equal(v.Pixels(10, ZhLat), v.ToScreen(ZhLat, lon10).X - v.ToScreen(ZhLat, ZhLon).X, 0);
    }

    [Fact]
    public void Clusters_MergeWhatOverlaps_AndLoseNothingInView()
    {
        var v = new MapView();
        v.Resize(800, 600);
        var pins = Enumerable.Range(0, 100).Select(i => (i, ZhLat + i % 10 * 0.0001, ZhLon + i / 50 * 0.5)).ToList();
        v.Fit(pins.Select(p => (p.Item2, p.Item3)).ToList());
        var c = v.Clusters(pins);
        Assert.InRange(c.Count, 2, 4);
        Assert.Equal(100, c.Sum(x => x.Items.Count));
    }

    [Fact]
    public void Circle_SplitsInsideAndOutside_AndLeavesOutPhotosWithoutALocation()
    {
        double north = ZhLat + 10 / 111.195; // 10 km away
        var files = new[] { At("near.jpg", ZhLat, ZhLon), At("edge.jpg", north, ZhLon), At("far.jpg", NyLat, NyLon), At("none.jpg", null, null) };
        var (inside, outside) = Geo.Split(files, ZhLat, ZhLon, 10.1);
        Assert.Equal(["near.jpg", "edge.jpg"], inside.Select(f => f.Name));
        Assert.Equal(["far.jpg"], outside.Select(f => f.Name));
        Assert.Equal(["near.jpg"], Geo.Split(files, ZhLat, ZhLon, 9.9).Inside.Select(f => f.Name));
        // What is drawn is what is counted.
        Assert.All(Geo.Ring(64, 179.9, 250, 36), p => Assert.Equal(250, Geo.Km(64, 179.9, p.Lat, p.Lon), 3));
    }

    sealed class FakeServer(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Asked.Add(r); return Task.FromResult(answer(r)); }
    }

    [Fact]
    public async Task Tiles_AreCached_Revalidated_AndSurviveGoingOffline()
    {
        bool offline = false;
        var server = new FakeServer(r =>
        {
            if (offline) throw new HttpRequestException("no network");
            if (r.RequestUri!.AbsolutePath.Contains("/9/")) return new(System.Net.HttpStatusCode.NotFound);
            if (r.Headers.IfNoneMatch.Count > 0) return new(System.Net.HttpStatusCode.NotModified);
            var ok = new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) };
            ok.Content.Headers.ContentType = new("image/png");
            ok.Headers.ETag = new("\"abc\"");
            return ok;
        });
        using var store = new TileStore(P("cache"), server);
        Assert.Equal([1, 2, 3], await store.Get(TileSource.Streets, 3, 1, 2));
        Assert.Equal("https://tile.openstreetmap.org/3/1/2.png", server.Asked[0].RequestUri!.ToString());
        Assert.NotEmpty(server.Asked[0].Headers.UserAgent);
        await store.Get(TileSource.Streets, 3, 1, 2);
        Assert.Single(server.Asked); // from disk
        var file = P("cache", "streets", "3", "1", "2.tile");
        Assert.True(File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddDays(6));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        Assert.Equal([1, 2, 3], await store.Get(TileSource.Streets, 3, 1, 2)); // asks whether it changed
        Assert.Equal(2, server.Asked.Count);
        Assert.Empty((await store.Get(TileSource.Streets, 9, 1, 2))!);
        offline = true;
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        Assert.Equal([1, 2, 3], await store.Get(TileSource.Streets, 3, 1, 2));
        Assert.Null(await store.Get(TileSource.Streets, 4, 1, 2));
    }

    // ---- through the dry run ----

    static MediaInfo Info(string f) => MetadataReader.Read(Scanner.Describe(f)!);

    [Fact]
    public void Locate_WritesMovesAndRemoves_WithUndo()
    {
        var (a, b) = (Photo("a/1.jpg", 1, T), Photo("a/2.jpg", 2, T));
        var before = Snapshot(P("a"));
        Run(Planner.Locate(new Dictionary<string, (double, double)?> { [a] = (ZhLat, ZhLon), [b] = (-33.8568, 151.2153) }, Rules));
        Assert.Equal((ZhLat, 151.2153), (Math.Round(Info(a).Latitude!.Value, 5), Math.Round(Info(b).Longitude!.Value, 5)));
        var plan = Planner.Locate(new Dictionary<string, (double, double)?> { [a] = (NyLat, NyLon), [b] = null }, Rules);
        Assert.All(plan.Items, i => Assert.NotNull(i.Edit!.Changes.Single().Old));
        Run(plan);
        Assert.Equal(NyLat, Info(a).Latitude!.Value, 4);
        Assert.False(Info(b).HasGps);
        Run(Executor.PlanUndo(Executor.NextToUndo()!, Rules));
        Run(Executor.PlanUndo(Executor.NextToUndo()!, Rules));
        Assert.Equal(before, Snapshot(P("a")));
    }

    [Fact]
    public void ZeroCoordinates_AreFlagged_CanBeRemoved_AndAreNeverSortedByPlace()
    {
        var f = Photo("a/1.jpg", 1, T);
        Tools.ExifTool.Execute(["-n", "-GPSLatitude=0", "-GPSLatitudeRef=N", "-GPSLongitude=0", "-GPSLongitudeRef=E", "-overwrite_original", f]);
        Assert.False(Info(f).HasGps);
        Assert.NotNull(Info(f).GpsProblem);
        Assert.Equal(P("out", "No location", "1.jpg"), Planner.Sort([f], P("out"), new([SortKey.Country, SortKey.State, SortKey.City]), false, Rules).Items[0].Final);
        Run(Planner.Locate(new Dictionary<string, (double, double)?> { [f] = null }, Rules));
        Assert.Null(Info(f).GpsProblem);
    }

    [Fact]
    public void Sort_ByPlace()
    {
        var f = Photo("a/1.jpg", 1, T);
        Run(Planner.Locate(new Dictionary<string, (double, double)?> { [f] = (43.6591, -70.2568) }, Rules));
        Assert.Equal(P("out", "United States", "Maine", "Portland", "1.jpg"), Planner.Sort([f], P("out"), new([SortKey.Country, SortKey.State, SortKey.City]), false, Rules).Items[0].Final);
    }
}
