using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using PhotoConsolidator.App;
using PhotoConsolidator.Core;
using Xunit;

namespace PhotoConsolidator.Tests;

/// <summary>What clicks and drags on the map do. Never uses the network or a real photo.</summary>
public sealed class MapSurfaceTests
{
    sealed class NoNetwork : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => throw new HttpRequestException("none"); }

    const double Lat = 43.66, Lon = -70.25;

    /// <summary>A 700 x 450 map with three photos in the middle and one to the east.</summary>
    static void OnMap(Action<MapSurface, Point> test)
    {
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try
            {
                var map = new MapSurface();
                map.Start(new ThumbnailLoader(), new TileStore(Path.Combine(Path.GetTempPath(), "fpc-no-cache"), new NoNetwork()), new CancellationToken(true));
                static MapSurface.Pin At(string n, double lon) => new(new FileRecord { Path = @"C:\none\" + n, Kind = MediaKind.Other }, Lat, lon, false, false);
                map.Pins = [At("a.jpg", Lon), At("b.jpg", Lon), At("c.jpg", Lon + 0.00001), At("east.jpg", Lon + 0.05)];
                map.Measure(new(700, 450));
                map.Arrange(new(0, 0, 700, 450));
                map.View.Center(Lat, Lon, 12);
                Redraw(map);
                test(map, new(350, 225));
            }
            catch (Exception e) { failed = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed is not null) throw new Xunit.Sdk.XunitException(failed.ToString());
    }

    static void Redraw(MapSurface m) { m.InvalidateVisual(); m.UpdateLayout(); }
    static void Click(MapSurface m, Point p, ModifierKeys k = ModifierKeys.None) { m.Press(p, 1, k); m.LetGo(p, k); Redraw(m); }
    static void Drag(MapSurface m, Point a, Point b, ModifierKeys k = ModifierKeys.None)
    {
        m.Press(a, 1, k);
        for (int i = 1; i <= 5; i++) m.MoveTo(a + (b - a) * i / 5);
        m.LetGo(b, k);
        Redraw(m);
    }

    [Fact]
    public void Click_OnAPin_PicksItsPhotos_AndCtrlAdds() => OnMap((m, mid) =>
    {
        var picked = new List<(int, bool)>();
        m.PinsPicked += (f, add) => picked.Add((f.Count, add));
        Click(m, mid);
        var (x, y) = m.View.ToScreen(Lat, Lon + 0.05);
        Click(m, new(x, y), ModifierKeys.Control);
        Assert.Equal([(3, false), (1, true)], picked);
    });

    [Fact]
    public void Click_OnEmptyMap_GivesThatPoint() => OnMap((m, _) =>
    {
        (double, double)? at = null;
        m.PointPicked += (la, lo) => at = (la, lo);
        Click(m, new(100, 80));
        var (x, y) = m.View.ToScreen(at!.Value.Item1, at.Value.Item2);
        Assert.Equal((100, 80), (Math.Round(x, 3), Math.Round(y, 3)));
    });

    [Fact]
    public void Circle_IsPlacedByAClick_EvenOnAPin_AndResizedByItsEdge_AndPansInside() => OnMap((m, mid) =>
    {
        bool picked = false;
        m.PinsPicked += (_, _) => picked = true;
        (m.CircleTool, m.RadiusKm) = (true, 2);
        Click(m, mid);
        Assert.False(picked);
        Assert.Equal((Lat, Lon), (Math.Round(m.Circle!.Value.Lat, 6), Math.Round(m.Circle.Value.Lon, 6)));
        double r = m.View.Pixels(2, Lat);
        Drag(m, new(mid.X + r, mid.Y), new(mid.X + 2 * r, mid.Y));
        Assert.Equal(4, m.RadiusKm, 1);
        Assert.Equal(Lon, m.View.Longitude, 6); // the map itself stayed
        Drag(m, new(mid.X + 20, mid.Y), new(mid.X + 70, mid.Y));
        Assert.Equal(4, m.RadiusKm, 1);
        Assert.Equal(mid.X + 50, m.View.ToScreen(Lat, Lon).X, 1); // panned, circle kept its place on the ground
        Assert.Equal(Lon, m.Circle.Value.Lon, 6);
    });

    [Fact]
    public void DraggingAPin_MovesItOnlyWhenSettingLocations() => OnMap((m, mid) =>
    {
        var moved = new List<(int Count, double Lat, double Lon)>();
        m.PinsMoved += (f, la, lo) => moved.Add((f.Count, la, lo));
        Drag(m, mid, new(mid.X, mid.Y - 100));
        Assert.Empty(moved); // panned
        m.View.Center(Lat, Lon, 12);
        Redraw(m);
        m.CanMovePins = true;
        var want = m.View.ToPlace(mid.X - 60, mid.Y - 100);
        Drag(m, mid, new(mid.X - 60, mid.Y - 100));
        Assert.Equal((3, Math.Round(want.Lat, 6), Math.Round(want.Lon, 6)), (moved.Single().Count, Math.Round(moved[0].Lat, 6), Math.Round(moved[0].Lon, 6)));
    });

    [Fact]
    public void ShiftDrag_SelectsTheBox_AndDoubleClick_ZoomsIn() => OnMap((m, mid) =>
    {
        var names = new List<string>();
        m.PinsPicked += (f, _) => names.AddRange(f.Select(x => x.Name));
        Drag(m, new(mid.X - 40, mid.Y - 40), new(mid.X + 40, mid.Y + 40), ModifierKeys.Shift);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg"], names);
        m.Press(mid, 2, ModifierKeys.None);
        Assert.True(m.View.Zoom > 12);
    });
}