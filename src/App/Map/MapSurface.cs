using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>Draws the map, pins and circle, and turns mouse and keyboard input into events. Decides nothing.</summary>
public sealed class MapSurface : FrameworkElement
{
    public sealed record Pin(FileRecord File, double Lat, double Lon, bool Selected, bool Flagged, bool Removed = false);
    public sealed record Ghost(FileRecord File, double Lat, double Lon, (double Lat, double Lon)? Old);

    const double PinSize = 44;
    static readonly Brush Back = Frozen("#E8ECEF"), Ink = Frozen("#1F2933"), Accent = Frozen("#1565A7"), Soft = Frozen("#7FB2DD"), Danger = Frozen("#B3261E"), Warn = Frozen("#9A5B00"), CircleFill = Frozen("#221565A7");
    static readonly Pen CirclePen = FrozenPen(Accent, 2.5), RoutePen = FrozenPen(Accent, 1.5), MovePen = FrozenPen(Warn, 2, DashStyles.Dash), BoxPen = FrozenPen(Accent, 1.5, DashStyles.Dash), White = FrozenPen(Brushes.White, 2);

    static Brush Frozen(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }
    static Pen FrozenPen(Brush b, double w, DashStyle? d = null) { var p = new Pen(b, w) { DashStyle = d ?? DashStyles.Solid }; p.Freeze(); return p; }

    ThumbnailLoader _thumbs = null!;
    TileStore _tiles = null!;
    CancellationToken _closed;
    readonly Dictionary<(string, int, int, int), (BitmapSource? Image, DateTime Retry)> _images = [];
    readonly HashSet<(string, int, int, int)> _loading = [];
    List<(TileSource Source, int Z, int X, int Y)> _wanted = [];
    readonly Dictionary<string, BitmapSource?> _pictures = new(StringComparer.OrdinalIgnoreCase);
    List<MapView.Cluster<Pin>> _clusters = [];

    public MapView View { get; } = new();
    public TileSource Source { get; set; } = TileSource.Streets;
    public IReadOnlyList<Pin> Pins { get; set; } = [];
    public IReadOnlyList<Ghost> Ghosts { get; set; } = [];
    public bool Route { get; set; }
    public (double Lat, double Lon)? Circle { get; set; }
    public double RadiusKm { get; set; } = 5;
    /// <summary>A click places the circle instead of picking pins.</summary>
    public bool CircleTool { get; set; }
    public bool CanMovePins { get; set; }
    /// <summary>The map service could not be reached for something on screen.</summary>
    public bool Offline { get; private set; }
    /// <summary>The service has no detailed picture for the middle of the screen.</summary>
    public bool NoPictureHere { get; private set; }

    public event Action<double, double>? PointPicked;
    public event Action<List<FileRecord>, bool>? PinsPicked;
    public event Action<List<FileRecord>, double, double>? PinsMoved;
    public event Action<PaneControl, double, double>? PhotosDropped;
    public event Action? CircleChanged;
    public event Action? StateChanged;

    public MapSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        AllowDrop = true;
        System.Windows.Automation.AutomationProperties.SetName(this, "Map");
        SizeChanged += (_, e) => { View.Resize(e.NewSize.Width, e.NewSize.Height); InvalidateVisual(); };
    }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(this);

    public void Start(ThumbnailLoader thumbs, TileStore tiles, CancellationToken closed) => (_thumbs, _tiles, _closed) = (thumbs, tiles, closed);

    // ---- drawing ----

    protected override void OnRender(DrawingContext g)
    {
        g.DrawRectangle(Back, null, new(RenderSize));
        if (_tiles is null || ActualWidth < 10) return;
        DrawTiles(g);
        if (Route) DrawRoute(g);
        if (Circle is { } c) DrawCircle(g, c);
        if (_box is { } b) g.DrawRectangle(CircleFill, BoxPen, b);
        _clusters = View.Clusters(Pins.Select(p => (p, p.Lat, p.Lon)));
        foreach (var k in _clusters)
        {
            int selected = k.Items.Count(p => p.Selected);
            DrawPin(g, k.X, k.Y, k.Items[0].File, k.Items.Count, selected == k.Items.Count ? Accent : selected > 0 ? Soft : Brushes.White, k.Items.Any(p => p.Removed) ? "remove" : k.Items.Any(p => p.Flagged) ? "!" : null, Danger);
        }
        foreach (var x in Ghosts.Take(500))
            if (x.Old is { } o) { var (ax, ay) = View.ToScreen(o.Lat, o.Lon); var (bx, by) = View.ToScreen(x.Lat, x.Lon); g.DrawLine(MovePen, new(ax, ay), new(bx, by)); }
        foreach (var k in View.Clusters(Ghosts.Select(x => (x, x.Lat, x.Lon))))
        {
            g.PushOpacity(0.65);
            DrawPin(g, k.X, k.Y, k.Items[0].File, k.Items.Count, Warn, "new", Warn);
            g.Pop();
        }
        if (_moving is { } m) { g.PushOpacity(0.65); DrawPin(g, m.X, m.Y, _pressed!.Items[0].File, _pressed.Items.Count, Warn, "new", Warn); g.Pop(); }
    }

    void DrawTiles(DrawingContext g)
    {
        int z = Math.Min(View.Zoom, Source.MaxZoom), n = 1 << z;
        double size = MapView.Tile * Math.Pow(2, View.Zoom - z);
        var (cx, cy) = View.Corner;
        var wanted = new List<(TileSource, int, int, int)>();
        bool offline = false, missing = false;
        int mx = (int)Math.Floor((cx + ActualWidth / 2) / size), my = (int)Math.Floor((cy + ActualHeight / 2) / size);
        for (int ty = Math.Max(0, (int)Math.Floor(cy / size)); ty <= Math.Min(n - 1, (int)Math.Floor((cy + ActualHeight) / size)); ty++)
            for (int tx = (int)Math.Floor(cx / size); tx <= (int)Math.Floor((cx + ActualWidth) / size); tx++)
            {
                int x = ((tx % n) + n) % n;
                double left = Math.Floor(tx * size - cx), top = Math.Floor(ty * size - cy);
                var area = new Rect(left, top, Math.Floor((tx + 1) * size - cx) - left, Math.Floor((ty + 1) * size - cy) - top);
                bool known = _images.TryGetValue((Source.Key, z, x, ty), out var hit);
                if (hit.Image is not null) { g.DrawImage(hit.Image, area); continue; }
                if (known && hit.Retry != DateTime.MaxValue) offline = true;
                if (known && hit.Retry == DateTime.MaxValue && tx == mx && ty == my) missing = true;
                if (!known || hit.Retry < DateTime.UtcNow) wanted.Add((Source, z, x, ty));
                // Until it arrives, or where there is none, enlarge part of a coarser picture.
                for (int up = 1; up <= Math.Min(z, 8); up++)
                {
                    var key = (Source.Key, z - up, x >> up, ty >> up);
                    if (_images.TryGetValue(key, out var big) && big.Image is { } image)
                    {
                        double part = 1.0 / (1 << up);
                        var crop = new ImageBrush(image) { Viewbox = new((x & ((1 << up) - 1)) * part, (ty & ((1 << up) - 1)) * part, part, part), Stretch = Stretch.Fill };
                        g.DrawRectangle(crop, null, area);
                        break;
                    }
                    if (known && hit.Retry == DateTime.MaxValue && !_images.ContainsKey(key)) { wanted.Add((Source, z - up, x >> up, ty >> up)); break; }
                }
            }
        // The middle of the screen first. Replaced on every redraw, so what has scrolled away is never fetched.
        _wanted = [.. wanted.Distinct().OrderBy(w => Math.Abs(w.Item3 - ((mx % n) + n) % n) + Math.Abs(w.Item4 - my))];
        if (offline != Offline || missing != NoPictureHere) { (Offline, NoPictureHere) = (offline, missing); Dispatcher.BeginInvoke(() => StateChanged?.Invoke()); }
        Dispatcher.BeginInvoke(LoadNext);
    }

    void LoadNext()
    {
        while (_loading.Count < 4 && !_closed.IsCancellationRequested)
        {
            int i = _wanted.FindIndex(w => !_loading.Contains((w.Source.Key, w.Z, w.X, w.Y)));
            if (i < 0) return;
            var w = _wanted[i];
            _wanted.RemoveAt(i);
            _loading.Add((w.Source.Key, w.Z, w.X, w.Y));
            _ = LoadTile(w.Source, w.Z, w.X, w.Y);
        }
    }

    async Task LoadTile(TileSource s, int z, int x, int y)
    {
        (BitmapSource?, DateTime) result = (null, DateTime.UtcNow.AddSeconds(30));
        try
        {
            var bytes = await Task.Run(() => _tiles.Get(s, z, x, y, _closed));
            if (bytes is { Length: 0 }) result = (null, DateTime.MaxValue);
            else if (bytes is not null) result = (await Task.Run(() => Decode(bytes)), DateTime.MaxValue);
        }
        catch (Exception) when (_closed.IsCancellationRequested) { return; }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException) { } // a damaged picture is like one not received
        finally { _loading.Remove((s.Key, z, x, y)); }
        if (_images.Count > 600) _images.Clear(); // still on disk
        _images[(s.Key, z, x, y)] = result;
        InvalidateVisual();
    }

    static BitmapSource Decode(byte[] bytes)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.StreamSource = new MemoryStream(bytes);
        b.EndInit();
        b.Freeze();
        return b;
    }

    void DrawPin(DrawingContext g, double x, double y, FileRecord file, int count, Brush frame, string? tag, Brush tagBack)
    {
        var r = new Rect(x - PinSize / 2, y - PinSize / 2, PinSize, PinSize);
        g.DrawRoundedRectangle(Ink, null, new(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), 6, 6);
        g.DrawRoundedRectangle(frame, null, r, 5, 5);
        r.Inflate(-4, -4);
        if (!_pictures.TryGetValue(file.Path, out var picture))
        {
            _pictures[file.Path] = null;
            if (file is { IsMedia: true, OnlineOnly: false }) _thumbs.Load(file, b => { _pictures[file.Path] = b; InvalidateVisual(); });
        }
        if (picture is null) g.DrawRectangle(Back, null, r);
        else g.DrawRectangle(new ImageBrush(picture) { Stretch = Stretch.UniformToFill }, null, r);
        if (count > 1) Badge(g, $"{count}", new(x + PinSize / 2, y - PinSize / 2), Ink);
        if (tag is not null) Badge(g, tag, new(x - PinSize / 2, y - PinSize / 2), tagBack);
    }

    void Badge(DrawingContext g, string text, Point at, Brush back)
    {
        var t = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), 11, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double w = Math.Max(18, t.Width + 10);
        g.DrawRoundedRectangle(back, White, new(at.X - w / 2, at.Y - 9, w, 18), 9, 9);
        g.DrawText(t, new(at.X - t.Width / 2, at.Y - t.Height / 2));
    }

    void DrawRoute(DrawingContext g)
    {
        Point? last = null;
        foreach (var p in Pins.Where(p => p.File.Info is { Taken: not null, LowConfidenceDate: false }).OrderBy(p => p.File.Info!.Taken))
        {
            var (x, y) = View.ToScreen(p.Lat, p.Lon);
            var here = new Point(x, y);
            if (last is { } l && (here - l).Length > 2) g.DrawLine(RoutePen, l, here);
            last = here;
        }
    }

    void DrawCircle(DrawingContext g, (double Lat, double Lon) c)
    {
        var (x, y) = View.ToScreen(c.Lat, c.Lon);
        var shape = new StreamGeometry();
        using (var s = shape.Open())
        {
            bool first = true;
            foreach (var (la, lo) in Geo.Ring(c.Lat, c.Lon, RadiusKm, 120))
            {
                var (px, py) = View.ToScreen(la, lo);
                px -= Math.Round((px - x) / View.World) * View.World;
                if (first) s.BeginFigure(new(px, py), true, true); else s.LineTo(new(px, py), true, true);
                first = false;
            }
        }
        g.DrawGeometry(CircleFill, CirclePen, shape);
        g.DrawEllipse(Accent, White, new(x, y), 5, 5);
    }

    // ---- input ----

    enum Grip { None, Pan, Ring, Box, Pin }
    Grip _grip;
    Point _from, _last;
    bool _dragged;
    MapView.Cluster<Pin>? _pressed;
    Point? _moving;
    Rect? _box;

    MapView.Cluster<Pin>? Hit(Point p) => _clusters.LastOrDefault(c => Math.Abs(c.X - p.X) <= PinSize / 2 && Math.Abs(c.Y - p.Y) <= PinSize / 2);

    bool OnRing(Point p)
    {
        if (!CircleTool || Circle is not { } c) return false;
        var (la, lo) = View.ToPlace(p.X, p.Y);
        return Math.Abs(View.Pixels(Geo.Km(la, lo, c.Lat, c.Lon) - RadiusKm, la)) < 8;
    }

    // The mouse events only pass on positions, so that tests can do exactly what a mouse does.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { Focus(); CaptureMouse(); Press(e.GetPosition(this), e.ClickCount, Keyboard.Modifiers); e.Handled = true; }
    protected override void OnMouseMove(MouseEventArgs e) => MoveTo(e.GetPosition(this));
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => LetGo(e.GetPosition(this), Keyboard.Modifiers);

    public void Press(Point p, int clicks, ModifierKeys keys)
    {
        _from = _last = p;
        _dragged = false;
        _pressed = CircleTool ? null : Hit(_from);
        if (clicks == 2 && _pressed is { Items.Count: > 1 } many) { View.Fit([.. many.Items.Select(p => (p.Lat, p.Lon))]); _pressed = null; InvalidateVisual(); return; }
        _grip = (keys & ModifierKeys.Shift) != 0 ? Grip.Box : OnRing(_from) ? Grip.Ring : _pressed is not null && CanMovePins ? Grip.Pin : Grip.Pan;
    }

    public void MoveTo(Point p)
    {
        if (_grip == Grip.None)
        {
            var over = CircleTool ? null : Hit(p);
            Cursor = OnRing(p) ? Cursors.SizeAll : over is not null ? Cursors.Hand : CircleTool ? Cursors.Cross : Cursors.Arrow;
            ToolTip = over is null ? null : Describe(over);
            return;
        }
        if (!_dragged && (p - _from).Length < 5) return;
        _dragged = true;
        switch (_grip)
        {
            case Grip.Pan: View.Pan(p.X - _last.X, p.Y - _last.Y); break;
            case Grip.Ring when Circle is { } c: var (la, lo) = View.ToPlace(p.X, p.Y); RadiusKm = Math.Clamp(Geo.Km(la, lo, c.Lat, c.Lon), 0.01, 20000); CircleChanged?.Invoke(); break;
            case Grip.Box: _box = new Rect(_from, p); break;
            case Grip.Pin: _moving = p; break;
        }
        _last = p;
        InvalidateVisual();
    }

    public void LetGo(Point p, ModifierKeys keys)
    {
        var (grip, dragged, pressed, box) = (_grip, _dragged, _pressed, _box);
        Release();
        bool add = (keys & ModifierKeys.Control) != 0;
        var (lat, lon) = View.ToPlace(p.X, p.Y);
        if (grip == Grip.Box && dragged && box is { } b)
        {
            PinsPicked?.Invoke(Pins.Where(x => { var (sx, sy) = View.ToScreen(x.Lat, x.Lon); return b.Contains(sx, sy); }).Select(x => x.File).ToList(), add);
            return;
        }
        if (grip == Grip.Pin && dragged) { PinsMoved?.Invoke([.. pressed!.Items.Select(i => i.File)], lat, lon); return; }
        if (grip == Grip.None || dragged) return;
        if (CircleTool) PlaceCircle(lat, lon);
        else if (pressed is not null) PinsPicked?.Invoke([.. pressed.Items.Select(i => i.File)], add);
        else PointPicked?.Invoke(lat, lon);
    }

    public void PlaceCircle(double lat, double lon) { Circle = (lat, lon); CircleChanged?.Invoke(); InvalidateVisual(); }

    void Release() { (_grip, _pressed, _moving, _box) = (Grip.None, null, null, null); ReleaseMouseCapture(); InvalidateVisual(); }
    protected override void OnLostMouseCapture(MouseEventArgs e) { if (_grip != Grip.None) Release(); }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var p = e.GetPosition(this);
        ZoomAt(p.X, p.Y, e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    public void ZoomAt(double x, double y, int by) { View.ZoomAt(x, y, by); InvalidateVisual(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        const double step = 80;
        switch (e.Key)
        {
            case Key.Left: View.Pan(step, 0); break;
            case Key.Right: View.Pan(-step, 0); break;
            case Key.Up: View.Pan(0, step); break;
            case Key.Down: View.Pan(0, -step); break;
            case Key.Add or Key.OemPlus: View.ZoomAt(ActualWidth / 2, ActualHeight / 2, 1); break;
            case Key.Subtract or Key.OemMinus: View.ZoomAt(ActualWidth / 2, ActualHeight / 2, -1); break;
            default: return;
        }
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnDrop(DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData("fpc-pane") is not PaneControl from) return;
        var p = e.GetPosition(this);
        var (lat, lon) = View.ToPlace(p.X, p.Y);
        Dispatcher.BeginInvoke(() => PhotosDropped?.Invoke(from, lat, lon));
    }

    static string Describe(MapView.Cluster<Pin> c)
    {
        var first = c.Items[0];
        var lines = c.Items.Take(5).Select(p => p.File.Name + (p.File.Info?.Taken is { } t ? $"  {t:g}" : "")).ToList();
        if (c.Items.Count > 5) lines.Add($"and {c.Items.Count - 5} more");
        return string.Join('\n', lines.Prepend(Row.PlaceName(first.Lat, first.Lon)));
    }
}
