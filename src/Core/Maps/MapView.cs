namespace PhotoConsolidator.Core;

/// <summary>What part of the world a map shows, and where things are on it. No drawing.</summary>
public sealed class MapView
{
    public const int Tile = 256, MinZoom = 2, MaxZoom = 19;
    public double Latitude { get; private set; } = 30;
    public double Longitude { get; private set; }
    public int Zoom { get; private set; } = MinZoom;
    public double Width { get; private set; } = 600;
    public double Height { get; private set; } = 400;

    public double World => Tile * Math.Pow(2, Zoom);
    public static double X(double lon) => (lon + 180) / 360;
    public static double Y(double lat) { var s = Math.Sin(Math.Clamp(lat, -85.05, 85.05) * Math.PI / 180); return 0.5 - Math.Log((1 + s) / (1 - s)) / (4 * Math.PI); }
    static double Lat(double y) => Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI;

    /// <summary>World position of the top left corner, in pixels.</summary>
    public (double X, double Y) Corner => (X(Longitude) * World - Width / 2, Y(Latitude) * World - Height / 2);

    public (double X, double Y) ToScreen(double lat, double lon)
    {
        var (cx, cy) = Corner;
        double x = X(lon) * World - cx;
        // The world repeats sideways; take the copy closest to the middle.
        x -= Math.Round((x - Width / 2) / World) * World;
        return (x, Y(lat) * World - cy);
    }

    public (double Lat, double Lon) ToPlace(double x, double y)
    {
        var (cx, cy) = Corner;
        double lon = (cx + x) / World * 360 - 180;
        lon -= Math.Floor((lon + 180) / 360) * 360;
        return (Lat(Math.Clamp((cy + y) / World, 0, 1)), lon);
    }

    public void Resize(double w, double h) => (Width, Height) = (Math.Max(1, w), Math.Max(1, h));
    public void Center(double lat, double lon, int? zoom = null) => (Latitude, Longitude, Zoom) = (Math.Clamp(lat, -85, 85), lon, Math.Clamp(zoom ?? Zoom, MinZoom, MaxZoom));
    public void Pan(double dx, double dy) { var (la, lo) = ToPlace(Width / 2 - dx, Height / 2 - dy); Center(la, lo); }

    /// <summary>Zooms so that the point under the mouse stays where it is.</summary>
    public void ZoomAt(double x, double y, int by)
    {
        var (la, lo) = ToPlace(x, y);
        Center(Latitude, Longitude, Zoom + by);
        var (nx, ny) = ToScreen(la, lo);
        Pan(x - nx, y - ny);
    }

    public void Fit(IReadOnlyCollection<(double Lat, double Lon)> points)
    {
        if (points.Count == 0) return;
        // Cut the globe at the widest empty stretch, so a trip across the date line still fits closely.
        var lons = points.Select(p => p.Lon).Distinct().Order().ToList();
        double gap = lons[0] + 360 - lons[^1], west = lons[0];
        for (int i = 1; i < lons.Count; i++) if (lons[i] - lons[i - 1] > gap) (gap, west) = (lons[i] - lons[i - 1], lons[i]);
        double span = 360 - gap, top = Y(points.Max(p => p.Lat)), bottom = Y(points.Min(p => p.Lat));
        int z = 16;
        while (z > MinZoom && (span / 360 * Tile * Math.Pow(2, z) > Width - 120 || (bottom - top) * Tile * Math.Pow(2, z) > Height - 120)) z--;
        double mid = west + span / 2;
        Center(Lat((top + bottom) / 2), mid > 180 ? mid - 360 : mid, z);
    }

    /// <summary>Length on screen of a distance at a given latitude.</summary>
    public double Pixels(double km, double lat) => km / (40075.017 * Math.Cos(lat * Math.PI / 180)) * World;

    public sealed record Cluster<T>(double X, double Y, List<T> Items);

    /// <summary>Puts pins that would cover each other into one. Only what is in view, plus a margin.</summary>
    public List<Cluster<T>> Clusters<T>(IEnumerable<(T Item, double Lat, double Lon)> pins, double size = 56)
    {
        var (cx, cy) = Corner;
        var cells = new Dictionary<(long, long), (double X, double Y, List<T> Items)>();
        foreach (var (item, lat, lon) in pins)
        {
            var (x, y) = ToScreen(lat, lon);
            if (x < -size || y < -size || x > Width + size || y > Height + size) continue;
            // Cells are fixed to the world, not the screen, so clusters do not jump while panning.
            var key = ((long)Math.Floor((x + cx) / size), (long)Math.Floor((y + cy) / size));
            cells[key] = cells.TryGetValue(key, out var c) ? (c.X + x, c.Y + y, c.Items) : (x, y, []);
            cells[key].Items.Add(item);
        }
        return cells.Values.Select(c => new Cluster<T>(c.X / c.Items.Count, c.Y / c.Items.Count, c.Items)).ToList();
    }
}
