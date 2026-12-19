using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>Where both pictures are looked at. Shared, so zooming or moving one does the same to the other.</summary>
public sealed class SharedView
{
    /// <summary>1 shows the whole picture.</summary>
    public double Zoom { get; private set; } = 1;
    public Point Center { get; private set; } = new(0.5, 0.5);
    public event Action? Changed;

    public void Set(double zoom, Point center)
    {
        Zoom = Math.Clamp(zoom, 1, 60);
        double half = 0.5 / Zoom;
        Center = new(Math.Clamp(center.X, half, 1 - half), Math.Clamp(center.Y, half, 1 - half));
        Changed?.Invoke();
    }
}

/// <summary>Draws one picture, and optionally the marked differences over it.</summary>
public sealed class CompareSurface : FrameworkElement
{
    readonly SharedView _view;
    Point? _drag;

    public BitmapSource? Image { get; private set; }
    public BitmapSource? Marks { get; private set; }
    Matrix _place = Matrix.Identity, _marksPlace = Matrix.Identity;
    double _aspect = 1;

    public CompareSurface(SharedView view)
    {
        _view = view;
        ClipToBounds = true;
        Cursor = Cursors.SizeAll;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        view.Changed += InvalidateVisual;
    }

    /// <param name="aspect">Shape of the first picture. Both are drawn in the same frame, so the same spot is in the same place.</param>
    /// <param name="place">Moves the picture within that frame to line it up.</param>
    public void Show(BitmapSource? image, double aspect, Matrix place, BitmapSource? marks, Matrix marksPlace)
    {
        (Image, _aspect, _place, Marks, _marksPlace) = (image, aspect, place, marks, marksPlace);
        InvalidateVisual();
    }

    /// <summary>The frame when the whole picture is shown.</summary>
    public Size Fitted()
    {
        double w = Math.Max(1, ActualWidth), h = Math.Max(1, ActualHeight);
        return w / h > _aspect ? new(h * _aspect, h) : new(w, w / _aspect);
    }

    Rect Frame()
    {
        var f = Fitted();
        double w = f.Width * _view.Zoom, h = f.Height * _view.Zoom;
        // Keep the picture in the middle as long as there is room around it.
        double x = w <= ActualWidth ? (ActualWidth - w) / 2 : Math.Clamp(ActualWidth / 2 - _view.Center.X * w, ActualWidth - w, 0);
        double y = h <= ActualHeight ? (ActualHeight - h) / 2 : Math.Clamp(ActualHeight / 2 - _view.Center.Y * h, ActualHeight - h, 0);
        return new(x, y, w, h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x26, 0x2D)), null, new(RenderSize));
        if (Image is null) return;
        var r = Frame();
        var frame = new Matrix(r.Width, 0, 0, r.Height, r.X, r.Y);
        void Draw(BitmapSource b, Matrix m) { dc.PushTransform(new MatrixTransform(m * frame)); dc.DrawImage(b, new(0, 0, 1, 1)); dc.Pop(); }
        Draw(Image, _place);
        if (Marks is not null) Draw(Marks, _marksPlace);
    }

    public void ZoomAt(Point at, double factor)
    {
        var r = Frame();
        var spot = new Point((at.X - r.X) / r.Width, (at.Y - r.Y) / r.Height);
        double zoom = Math.Clamp(_view.Zoom * factor, 1, 60);
        var f = Fitted();
        _view.Set(zoom, new(spot.X + (ActualWidth / 2 - at.X) / (f.Width * zoom), spot.Y + (ActualHeight / 2 - at.Y) / (f.Height * zoom)));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e) { ZoomAt(e.GetPosition(this), Math.Pow(1.25, e.Delta / 120.0)); e.Handled = true; }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { if (e.ClickCount == 2) _view.Set(1, new(0.5, 0.5)); else { _drag = e.GetPosition(this); CaptureMouse(); } }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { _drag = null; ReleaseMouseCapture(); }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag is not { } from) return;
        var (to, r) = (e.GetPosition(this), Frame());
        _drag = to;
        _view.Set(_view.Zoom, new(_view.Center.X - (to.X - from.X) / r.Width, _view.Center.Y - (to.Y - from.Y) / r.Height));
    }
}

/// <summary>Two copies of a photo side by side or in turn, with zoom shared between them and the differences marked on request.</summary>
public sealed class CompareWindow : Window
{
    readonly MainWindow _main;
    readonly List<string> _paths;
    readonly SharedView _view = new();
    readonly CompareSurface _left, _right;
    readonly TextBlock _result = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _leftText = new() { TextWrapping = TextWrapping.Wrap, MinHeight = 54 }, _rightText = new() { TextWrapping = TextWrapping.Wrap, MinHeight = 54 };
    readonly RadioButton _side = new() { Content = "Side by side", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Zoom with the wheel and drag to move; both pictures follow" };
    readonly RadioButton _flicker = new() { Content = "Flicker", VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0), ToolTip = "Shows them in turn in the same place, so that anything that changed jumps out (Space switches by hand)" };
    readonly CheckBox _marks = new() { Content = "Highlight differences", VerticalAlignment = VerticalAlignment.Center, Margin = new(24, 0, 0, 0), ToolTip = "Marks what changed, such as a moved hand or closed eyes (H)" };
    readonly Slider _faint = new() { Minimum = 0, Maximum = 1, Value = 0.5, Width = 110, VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 0, 0), ToolTip = "Left: only large changes. Right: also faint ones." };
    readonly CheckBox _lineUp = new() { Content = "Line them up", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new(24, 0, 0, 0), ToolTip = "Moves the second picture so that both show the scene in the same place, for shots where the camera moved a little" };
    readonly Slider _moment = new() { Minimum = 0.02, Maximum = 0.98, Value = 0.36, Width = 160, VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 0, 0), ToolTip = "Which moment of the videos to compare" };
    readonly StackPanel _moments;
    readonly DispatcherTimer _turn = new() { Interval = TimeSpan.FromMilliseconds(700) }, _later = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Grid _body = new();
    CancellationTokenSource _work = new();
    BitmapSource? _a, _b;
    PictureDifference? _found;
    int _first, _second = 1;
    bool _showSecond, _reload;

    public CompareWindow(MainWindow main, Window owner, IReadOnlyList<string> paths)
    {
        (_main, Owner, _paths) = (main, owner, [.. paths]);
        Title = "Compare";
        (Width, Height, MinWidth, MinHeight) = (Math.Min(1500, SystemParameters.WorkArea.Width - 60), Math.Min(900, SystemParameters.WorkArea.Height - 60), 760, 420);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        FontSize = main.FontSize;
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(ForegroundProperty, "Ink");
        (_left, _right) = (new(_view), new(_view));
        System.Windows.Automation.AutomationProperties.SetName(_faint, "How faint a difference may be");
        System.Windows.Automation.AutomationProperties.SetName(_moment, "Moment of the videos");
        _side.GroupName = _flicker.GroupName = "how" + GetHashCode();

        _moments = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(24, 0, 0, 0), Children = { new TextBlock { Text = "Moment", VerticalAlignment = VerticalAlignment.Center }, _moment } };
        var fit = OverlayWindow.Button("Fit", () => _view.Set(1, new(0.5, 0.5)));
        var full = OverlayWindow.Button("100%", () => { if (_a is not null) _view.Set(_a.PixelWidth / VisualTreeHelper.GetDpi(this).DpiScaleX / _left.Fitted().Width, _view.Center); });
        fit.MinWidth = full.MinWidth = 60;
        fit.Margin = new(24, 0, 4, 0);
        var bar = new WrapPanel { Margin = new(0, 0, 0, 8) };
        foreach (var e in new UIElement[] { _side, _flicker, _marks, _faint, _lineUp, _moments, fit, full }) bar.Children.Add(e);

        _body.ColumnDefinitions.Add(new()); _body.ColumnDefinitions.Add(new() { Width = new(8) }); _body.ColumnDefinitions.Add(new());
        _body.RowDefinitions.Add(new()); _body.RowDefinitions.Add(new() { Height = GridLength.Auto }); _body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        void Put(UIElement e, int row, int column) { Grid.SetRow(e, row); Grid.SetColumn(e, column); _body.Children.Add(e); }
        Put(_left, 0, 0); Put(_right, 0, 2);
        if (_paths.Count > 2) { Put(Picker(0), 1, 0); Put(Picker(1), 1, 2); }
        Put(_leftText, 2, 0); Put(_rightText, 2, 2);

        var dock = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(bar, Dock.Top);
        _result.Margin = new(0, 0, 0, 8);
        DockPanel.SetDock(_result, Dock.Top);
        dock.Children.Add(bar); dock.Children.Add(_result); dock.Children.Add(_body);
        Content = dock;

        RoutedEventHandler draw = (_, _) => Draw();
        foreach (var t in new ToggleButton[] { _side, _flicker, _marks, _lineUp }) { t.Checked += draw; t.Unchecked += draw; }
        _turn.Tick += (_, _) => { _showSecond = !_showSecond; Draw(); };
        _faint.ValueChanged += (_, _) => { _later.Stop(); _later.Start(); };
        _moment.ValueChanged += (_, _) => { _reload = true; _later.Stop(); _later.Start(); };
        _later.Tick += (_, _) => { _later.Stop(); if (_reload) Load(); else Work(); _reload = false; };
        PreviewKeyDown += Key_Down;
        // Belongs to the list it was opened from, so it goes when that does.
        DependencyPropertyChangedEventHandler gone = (_, e) => { if (e.NewValue is false) Close(); };
        owner.IsVisibleChanged += gone;
        Closed += (_, _) => { owner.IsVisibleChanged -= gone; _turn.Stop(); _later.Stop(); _work.Cancel(); };
        Load();
    }

    ComboBox Picker(int which)
    {
        var c = new ComboBox { ItemsSource = _paths.Select((p, n) => $"{n + 1}: {Path.GetFileName(p)}").ToList(), SelectedIndex = which, Margin = new(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(c, which == 0 ? "Copy on the left" : "Copy on the right");
        c.SelectionChanged += (_, _) => { if (which == 0) _first = c.SelectedIndex; else _second = c.SelectedIndex; Load(); };
        return c;
    }

    void Key_Down(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Space) { if (_flicker.IsChecked != true) _flicker.IsChecked = true; _turn.Stop(); _showSecond = !_showSecond; Draw(false); }
        else if (e.Key == Key.H) _marks.IsChecked = _marks.IsChecked != true;
        else if (e.Key is Key.Add or Key.OemPlus) _view.Set(_view.Zoom * 1.25, _view.Center);
        else if (e.Key is Key.Subtract or Key.OemMinus) _view.Set(_view.Zoom / 1.25, _view.Center);
        else return;
        e.Handled = true;
    }

    CancellationToken Restart() { _work.Cancel(); _work = new(); return _work.Token; }

    async void Load()
    {
        var ct = Restart();
        var (p, q, moment) = (_paths[_first], _paths[_second], _moment.Value);
        bool video = FileTypes.KindOf(p) == MediaKind.Video || FileTypes.KindOf(q) == MediaKind.Video;
        _moments.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        (_a, _b, _found) = (null, null, null);
        _result.Text = "Opening both…";
        Draw();
        try
        {
            var (a, b) = await Task.Run(() =>
            {
                var files = new[] { Scanner.Describe(p), Scanner.Describe(q) };
                _main.Indexer.LoadInfo(files.OfType<FileRecord>().Where(f => !f.OnlineOnly).ToList(), null, ct);
                // Both videos at the same second, since copies can differ a little in length.
                double length = files.Min(f => f?.Info?.DurationSeconds ?? double.MaxValue);
                BitmapSource? Open(FileRecord? f) => f is null or { OnlineOnly: true } ? null
                    : f.Kind == MediaKind.Video ? VideoFrames.Show(f, f.Info?.DurationSeconds is { } d and > 0 ? length * moment / d : moment, 1920, ct) : Imaging.Load(f.Path, 4096, f.Info?.Orientation ?? 1);
                return ((File: files[0], Image: Open(files[0])), (File: files[1], Image: Open(files[1])));
            }, ct);
            if (ct.IsCancellationRequested) return;
            (_a, _b) = (a.Image, b.Image);
            Facts(_leftText, p, a.File, a.Image is null);
            Facts(_rightText, q, b.File, b.Image is null);
            Draw();
            Work();
        }
        catch (OperationCanceledException) { }
    }

    static void Facts(TextBlock t, string path, FileRecord? f, bool unseen)
    {
        var row = new Row(path, false, f, null!);
        t.Inlines.Clear();
        t.Inlines.Add(new System.Windows.Documents.Run(row.Name) { FontWeight = FontWeights.SemiBold });
        t.Inlines.Add("  " + string.Join("  ·  ", new[] { row.SizeText, row.DimensionsText, row.DurationText, row.TakenText, row.CameraText }.Where(s => s.Length > 0)) + "\n" + Row.Shorten(row.Folder, 90));
        var problem = f is null ? "File not found" : f.OnlineOnly ? "Online only; not downloaded" : f.Info?.Damage is { } d ? "Damaged: " + d : unseen ? "Windows cannot open this picture" : null;
        if (problem is null) return;
        var r = new System.Windows.Documents.Run("\n⚠ " + problem);
        r.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Danger");
        t.Inlines.Add(r);
    }

    async void Work()
    {
        if (_a is null || _b is null) { _result.Text = "Only files that can be opened can be compared."; return; }
        var ct = Restart();
        var (a, b, faint) = (_a, _b, _faint.Value);
        _result.Text = "Looking for differences…";
        try
        {
            var found = await Task.Run(() => Difference.Find(a, b, faint, ct), ct);
            if (ct.IsCancellationRequested) return;
            _found = found;
            _result.Text = Describe(found);
            Draw();
        }
        catch (Exception e) when (e is OperationCanceledException or AggregateException) { }
    }

    public static string Describe(PictureDifference d) => !d.SameScene ? "These look like two different pictures, so no differences are marked." : (d.Areas == 0 ? "No differences found, apart from size and compression."
        : d.Share > 0.35 ? "These pictures differ almost everywhere."
        : $"{d.Areas} area{(d.Areas == 1 ? "" : "s")} differ{(d.Areas == 1 ? "s" : "")}, {(d.Share < 0.01 ? "less than 1%" : $"about {d.Share:P0}")} of the picture.")
        + (d.Shifted ? " The camera had moved between them, or one is cropped." : "") + (d.Recolored ? " The colors differ overall, so marks can be about color alone." : "") + (d.OtherShape ? " They have different proportions, so one is stretched here." : "");

    void Draw(bool run = true)
    {
        bool flicker = _flicker.IsChecked == true;
        if (flicker && run) _turn.Start(); else _turn.Stop();
        if (!flicker) _showSecond = false;
        _right.Visibility = flicker ? Visibility.Hidden : Visibility.Visible;
        Grid.SetColumnSpan(_left, flicker ? 3 : 1);
        double aspect = _a is { } a ? (double)a.PixelWidth / a.PixelHeight : _b is { } b ? (double)b.PixelWidth / b.PixelHeight : 1.5;
        var toFirst = _found?.SecondToFirst ?? Matrix.Identity;
        var fromFirst = toFirst;
        fromFirst.Invert();
        bool lined = _lineUp.IsChecked == true;
        var marks = _marks.IsChecked == true ? _found?.Overlay : null;
        void First(CompareSurface s) => s.Show(_a, aspect, Matrix.Identity, marks, Matrix.Identity);
        void Second(CompareSurface s) => s.Show(_b, aspect, lined ? toFirst : Matrix.Identity, marks, lined ? Matrix.Identity : fromFirst);
        if (_showSecond) Second(_left); else First(_left);
        Second(_right);
        _leftText.Opacity = flicker && _showSecond ? 0.35 : 1;
        _rightText.Opacity = flicker && !_showSecond ? 0.35 : 1;
    }
}
