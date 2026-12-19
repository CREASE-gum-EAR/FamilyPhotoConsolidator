using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

public enum MapMode { Show, Outliers, Set }

/// <summary>The map that covers the pane opposite the photos. Location changes are only collected here; they go through the normal dry run.</summary>
public partial class MapPanel : UserControl
{
    sealed record Planned(FileRecord File, (double Lat, double Lon)? To, string Why) { public string Where => To is { } t ? Row.PlaceAndPoint(t.Lat, t.Lon) : "(removed)"; }
    sealed record Suspect(FileRecord File, string Reason) { public string Place => File.Info is { HasGps: true } i ? Row.PlaceName(i.Latitude!.Value, i.Longitude!.Value) : ""; }

    readonly MainWindow _main;
    readonly PaneControl _pane;
    readonly TileStore _tiles;
    readonly CancellationTokenSource _closed = new();
    readonly TileSource _streets;
    List<FileRecord> _files;
    HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, string> _flags = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Planned> _planned = new(StringComparer.OrdinalIgnoreCase);
    string? _folder, _camera;
    DateTime? _since, _until;
    bool _fitted, _settingRadius, _searching;
    int _request;

    static double UnitKm => Geo.Metric ? 1 : 1.609344;

    public MapPanel(MainWindow main, PaneControl pane, List<FileRecord> files, MapMode mode, string cacheFolder, string? streetUrl)
    {
        (_main, _pane, _files, _folder) = (main, pane, files, pane.CurrentFolder);
        _tiles = new(cacheFolder);
        _streets = string.IsNullOrWhiteSpace(streetUrl) ? TileSource.Streets : TileSource.Streets with { Url = streetUrl, Key = "streets-own" };
        InitializeComponent();
        Surface.Start(main.Thumbs, _tiles, _closed.Token);
        Surface.Source = _streets;
        CreditText.Text = _streets.Credit;
        Surface.PointPicked += (la, lo) => { if (Mode == MapMode.Set) { SetPoint(la, lo); Plan(SelectedFiles(), (la, lo), "Clicked on the map"); } };
        Surface.PinsPicked += (f, add) => Select(add ? SelectedFiles().Concat(f) : f);
        Surface.PinsMoved += (f, la, lo) => Plan(f, (la, lo), "Pin moved");
        Surface.PhotosDropped += (from, la, lo) => { if (from != _pane || _main.Preview is not null) return; Mode = MapMode.Set; SetPoint(la, lo); Plan(SelectedFiles(), (la, lo), "Dropped on the map"); };
        Surface.CircleChanged += ShowRadius;
        Surface.StateChanged += ShowNotice;
        UnitText.Text = Geo.Metric ? "km" : "mi";
        foreach (var r in new[] { "0.1", "0.5", "1", "5", "25", "100", "500" }) RadiusBox.Items.Add(r);
        Surface.RadiusKm = 5 * UnitKm;
        ShowRadius();
        SelectionChanged();
        Mode = mode;
        // Fit once the size is known.
        Surface.SizeChanged += (_, _) => { if (!_fitted && Surface.ActualWidth > 50) { _fitted = true; Fit(); } };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { _main.CloseMap(); e.Handled = true; } };
        Task.Run(_tiles.Trim);
    }

    public void Shut() { _closed.Cancel(); foreach (var r in _pane.Rows) r.Note = null; _tiles.Dispose(); }

    public MapMode Mode
    {
        get => SetTab.IsChecked == true ? MapMode.Set : OutlierTab.IsChecked == true ? MapMode.Outliers : MapMode.Show;
        set => (value switch { MapMode.Set => SetTab, MapMode.Outliers => OutlierTab, _ => ShowTab }).IsChecked = true;
    }

    void Mode_Checked(object s, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        ShowPart.Visibility = Mode == MapMode.Show ? Visibility.Visible : Visibility.Hidden;
        OutlierPart.Visibility = Mode == MapMode.Outliers ? Visibility.Visible : Visibility.Hidden;
        SetPart.Visibility = Mode == MapMode.Set ? Visibility.Visible : Visibility.Hidden;
        if (Mode == MapMode.Set && CircleBox.IsChecked == true) CircleBox.IsChecked = false; // a click now places photos
        Redraw();
    }

    // ---- what is shown ----

    bool Passes(FileRecord f) =>
        (_camera is null || f.Info?.Camera == _camera) && (_since is null || f.Info?.Taken >= _since) && (_until is null || f.Info?.Taken < _until.Value.AddDays(1));

    List<FileRecord> Shown => _files.Where(Passes).ToList();
    List<FileRecord> Located => _files.Where(f => Passes(f) && f.Info is { HasGps: true }).ToList();
    List<FileRecord> SelectedFiles() => _files.Where(f => _selected.Contains(f.Path)).ToList();
    static (double Lat, double Lon)? PointOf(FileRecord f) => f.Info is { HasGps: true } i ? (i.Latitude!.Value, i.Longitude!.Value) : null;

    /// <summary>Draws pins, planned positions and counts again from the current facts. Called after anything changes.</summary>
    public void Redraw()
    {
        var shown = Shown;
        var flags = Mode == MapMode.Outliers ? Geo.FindOutliers(shown) : [];
        _flags = flags.ToDictionary(f => f.File.Path, f => f.Reason, StringComparer.OrdinalIgnoreCase);
        var located = shown.Where(f => f.Info is { HasGps: true }).ToList();
        bool dry = _main.Preview is not null;
        bool Removed(FileRecord f) => dry ? _main.Preview!.ChangesFor(f.Path)?.GetValueOrDefault(TagField.Gps) is { New: null } : _planned.TryGetValue(f.Path, out var p) && p.To is null;
        Surface.Pins = [.. located.Select(f => new MapSurface.Pin(f, f.Info!.Latitude!.Value, f.Info.Longitude!.Value, _selected.Contains(f.Path), _flags.ContainsKey(f.Path), Removed(f)))];
        // During a dry run the map shows the plan itself, exactly like the pane does.
        Surface.Ghosts = [.. _files.Select(f => (f, To: dry ? _main.Preview!.ChangesFor(f.Path)?.GetValueOrDefault(TagField.Gps)?.New is { } v ? TagMap.ParseGps(v) : null : _planned.GetValueOrDefault(f.Path)?.To))
            .Where(x => x.To is not null).Select(x => new MapSurface.Ghost(x.f, x.To!.Value.Lat, x.To.Value.Lon, PointOf(x.f)))];
        Surface.CanMovePins = Mode == MapMode.Set && !dry;
        Surface.Route = RouteBox.IsChecked == true;
        Surface.InvalidateVisual();
        Frame.SetResourceReference(Border.BorderBrushProperty, dry ? "Warn" : "Line");

        int without = shown.Count - located.Count, bad = shown.Count(f => f.Info?.GpsProblem is not null);
        ShowText.Text = $"{shown.Count} photos and videos: {located.Count} with a location, {without} without{(bad > 0 ? $" ({bad} with coordinates that cannot be right)" : "")}." + (Filtered ? $" {_files.Count - shown.Count} hidden by the filter." : "");
        WithoutButton.IsEnabled = without > 0;
        if (Mode == MapMode.Outliers)
        {
            OutlierList.ItemsSource = flags.Select(f => new Suspect(f.File, f.Reason)).ToList();
            OutlierText.Text = flags.Count == 0 ? "No location looks wrong." : $"{flags.Count} of {shown.Count} look wrong. Check them; some may be right.";
            FlaggedButton.IsEnabled = FixButton.IsEnabled = flags.Count > 0;
        }
        PlanList.ItemsSource = _planned.Values.OrderBy(p => p.File.Path, StringComparer.OrdinalIgnoreCase).ToList();
        SetHelp.Visibility = _planned.Count == 0 ? Visibility.Visible : Visibility.Hidden;
        PreviewButton.IsEnabled = _planned.Count > 0 && !dry;
        PreviewButton.Content = _planned.Count > 0 ? $"Preview {_planned.Count}…" : "Preview…";
        ClearButton.IsEnabled = _planned.Count > 0 && !dry;
        CountCircle();
        SelectionChanged();
        MarkRows();
    }

    /// <summary>Says in the photo pane which files have no location, and why one is flagged.</summary>
    public void MarkRows()
    {
        var byPath = _files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var r in _pane.Rows)
            r.Note = !byPath.TryGetValue(r.Path, out var f) ? null : _flags.TryGetValue(f.Path, out var why) ? "⚠ " + why : f.Info is { HasGps: true } ? null : f.Info?.GpsProblem is { } bad ? "⚠ " + bad : f.OnlineOnly ? "Online only, not read" : "○ No location";
    }

    void ShowNotice()
    {
        NoticeText.Text = Surface.Offline ? "No connection to the map service. Pins, the circle, coordinates and copying locations still work."
            : Surface.NoPictureHere && Surface.Source.Key == "aerial" ? "No detailed aerial photos here: USGS covers the United States only. Switch to Streets." : "";
        Notice.Visibility = NoticeText.Text.Length > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    void Fit()
    {
        var points = Located.Select(f => PointOf(f)!.Value).ToList();
        if (points.Count == 0) Surface.View.Center(25, 0, 2); else Surface.View.Fit(points);
        Surface.InvalidateVisual();
    }

    // ---- selection, both ways ----

    void Select(IEnumerable<FileRecord> files)
    {
        var paths = files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int n = _pane.SelectPaths(paths);
        _main.Say($"{n} file(s) selected" + (n < paths.Count ? $"; {paths.Count - n} more are hidden by the filter of that pane." : ". Choose Copy, Move or any other operation; the map closes by itself when needed."));
    }

    /// <summary>The selection in the photo pane changed.</summary>
    public async void PaneSelected()
    {
        int request = ++_request;
        var rows = _pane.Selected.Where(r => r.Record is { IsMedia: true }).ToList();
        _selected = rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = _files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = _pane.Selected.Where(r => r.IsFolder && !r.IsGhost).Select(r => r.Path).ToList();
        if (folders.Count > 0)
        {
            // A folder chosen while the map is open: its photos join the map, and are listed so they can be picked from it.
            var token = _closed.Token;
            var found = await Task.Run(() =>
            {
                var f = folders.SelectMany(d => Scanner.Files(d, true, null, token)).Where(x => x.IsMedia && !known.Contains(x.Path)).ToList();
                _main.Indexer.LoadInfo(f, null, token);
                return f;
            });
            if (request != _request || _closed.IsCancellationRequested) return;
            if (found.Count == 0) { _main.Say("There are no photos or videos in that folder that are not on the map already."); return; }
            _files = [.. _files, .. found];
            _pane.ShowList("Photos on the map", _files.Select(f => f.Path), true);
            _folder = _pane.CurrentFolder;
            _main.Say($"{found.Count} photo(s) and video(s) added to the map.");
            Redraw();
            Fit();
            return;
        }
        var more = rows.Where(r => !known.Contains(r.Path)).Select(r => Scanner.Describe(r.Path)).OfType<FileRecord>().ToList();
        if (more.Count > 0)
        {
            // Files not on the map yet: add them, or start over when they are from another folder.
            await Task.Run(() => _main.Indexer.LoadInfo(more));
            if (request != _request || _closed.IsCancellationRequested) return;
            bool same = string.Equals(_folder, _pane.CurrentFolder, StringComparison.OrdinalIgnoreCase);
            _files = same ? [.. _files, .. more] : more;
            _folder = _pane.CurrentFolder;
            if (!same) { _planned.Clear(); Redraw(); Fit(); return; }
        }
        Redraw();
    }

    void SelectionChanged()
    {
        int n = SelectedFiles().Count;
        bool dry = _main.Preview is not null;
        SetText.Text = $"{n} selected";
        UseButton.IsEnabled = !dry && n > 0 && Typed is not null;
        RemoveButton.IsEnabled = !dry && SelectedFiles().Any(f => f.Info is { HasGps: true } or { GpsProblem: not null });
        CopyButton.IsEnabled = SelectedFiles().Any(f => f.Info is { HasGps: true });
        SuggestButton.IsEnabled = !dry && SelectedFiles().Any(f => f.Info is not { HasGps: true });
    }

    /// <summary>Reads the files again after an operation changed them.</summary>
    public async void Refresh()
    {
        int request = ++_request;
        var paths = _files.Select(f => f.Path).ToList();
        var now = await Task.Run(() => { var f = paths.Select(Scanner.Describe).OfType<FileRecord>().ToList(); _main.Indexer.LoadInfo(f); return f; });
        if (request != _request || _closed.IsCancellationRequested) return;
        _files = now;
        // What has been carried out is no longer planned; anything skipped stays on the list.
        foreach (var p in _planned.Values.ToList())
            if (now.FirstOrDefault(f => f.Path.Equals(p.File.Path, StringComparison.OrdinalIgnoreCase)) is not { } f || (p.To is { } t ? PointOf(f) is { } o && Geo.Km(o.Lat, o.Lon, t.Lat, t.Lon) < 0.01 : f.Info is { HasGps: false, GpsProblem: null })) _planned.Remove(p.File.Path);
        Redraw();
    }

    void Without_Click(object s, RoutedEventArgs e) => Select(Shown.Where(f => f.Info is not { HasGps: true }));
    void All_Click(object s, RoutedEventArgs e) => Select(Located);
    void Route_Click(object s, RoutedEventArgs e) => Redraw();

    // ---- circle ----

    void Circle_Click(object s, RoutedEventArgs e) => ToggleCircle();

    void ToggleCircle()
    {
        bool on = CircleBox.IsChecked == true;
        Surface.CircleTool = on;
        if (!on) Surface.Circle = null;
        // Starts in the middle with a size that fits the view; click to put it elsewhere.
        else { var v = Surface.View; Surface.RadiusKm = Nice(Math.Min(v.Width, v.Height) / 4 / v.Pixels(1, v.Latitude) / UnitKm) * UnitKm; Surface.PlaceCircle(v.Latitude, v.Longitude); }
        Surface.InvalidateVisual();
        CountCircle();
    }

    static double Nice(double v) { double p = Math.Pow(10, Math.Floor(Math.Log10(Math.Clamp(v, 0.01, 5000)))), m = v / p; return (m >= 5 ? 5 : m >= 2 ? 2 : 1) * p; }

    void ShowRadius()
    {
        double v = Surface.RadiusKm / UnitKm;
        _settingRadius = true;
        RadiusBox.Text = v.ToString(v >= 10 ? "0" : v >= 1 ? "0.#" : "0.##", CultureInfo.CurrentCulture);
        _settingRadius = false;
        CountCircle();
    }

    void Radius_Changed(object s, TextChangedEventArgs e)
    {
        if (_settingRadius || !double.TryParse(RadiusBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) && !double.TryParse(RadiusBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v <= 0) return;
        Surface.RadiusKm = Math.Min(v * UnitKm, 20000);
        Surface.InvalidateVisual();
        CountCircle();
    }

    (List<FileRecord> Inside, List<FileRecord> Outside) Split() => Surface.Circle is { } c ? Geo.Split(Located, c.Lat, c.Lon, Surface.RadiusKm) : ([], []);

    void CountCircle()
    {
        var (a, b) = Split();
        bool on = Surface.Circle is not null;
        (InsideButton.IsEnabled, OutsideButton.IsEnabled) = (on && a.Count > 0, on && b.Count > 0);
        (InsideButton.Content, OutsideButton.Content) = on ? ($"Inside: {a.Count}", $"Outside: {b.Count}") : ("Inside", "Outside");
    }

    void Inside_Click(object s, RoutedEventArgs e) => Select(Split().Inside);
    void Outside_Click(object s, RoutedEventArgs e) => Select(Split().Outside);

    // ---- outliers ----

    void Flagged_Click(object s, RoutedEventArgs e) => Select(_files.Where(f => _flags.ContainsKey(f.Path)).ToList());
    void Fix_Click(object s, RoutedEventArgs e) { Select(_files.Where(f => _flags.ContainsKey(f.Path)).ToList()); Mode = MapMode.Set; }

    void Outlier_Selected(object s, SelectionChangedEventArgs e)
    {
        if (OutlierList.SelectedItem is not Suspect x || e.AddedItems.Count == 0) return;
        _pane.Reveal(x.File.Path);
        if (PointOf(x.File) is { } p) { Surface.View.Center(p.Lat, p.Lon, Math.Max(Surface.View.Zoom, 9)); Surface.InvalidateVisual(); }
    }

    // ---- setting locations ----

    (double Lat, double Lon)? Typed => TagMap.ParseGps(PointBox.Text) is { } p && Geo.Problem(p.Lat, p.Lon) is null ? p : null;
    void SetPoint(double lat, double lon) => PointBox.Text = TagMap.GpsText(lat, lon);
    void Point_Changed(object s, TextChangedEventArgs e) { PointHint.Visibility = PointBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden; if (_main is not null) SelectionChanged(); }

    void Plan(IReadOnlyCollection<FileRecord> files, (double, double)? to, string why)
    {
        if (_main.Preview is not null) return;
        if (files.Count == 0) { _main.Say("Select the photos to place in the other pane first."); return; }
        foreach (var f in files) _planned[f.Path] = new(f, to, why);
        Redraw();
    }

    void Use_Click(object s, RoutedEventArgs e)
    {
        if (Typed is not { } p) return;
        Plan(SelectedFiles(), p, "Coordinates");
        Surface.View.Center(p.Lat, p.Lon);
        Surface.InvalidateVisual();
    }

    void Remove_Click(object s, RoutedEventArgs e) => Plan([.. SelectedFiles().Where(f => f.Info is { HasGps: true } or { GpsProblem: not null })], null, "Remove");
    void Center_Click(object s, RoutedEventArgs e) => SetPoint(Surface.View.Latitude, Surface.View.Longitude);

    void Copy_Click(object s, RoutedEventArgs e)
    {
        if (SelectedFiles().FirstOrDefault(f => f.Info is { HasGps: true }) is not { } f) return;
        var p = PointOf(f)!.Value;
        SetPoint(p.Lat, p.Lon);
        _main.Say($"Location of {f.Name} copied. Select the photos that should get it, then choose \"Use for selected\".");
    }

    async void Suggest_Click(object s, RoutedEventArgs e)
    {
        if (!double.TryParse(LimitBox.Text, out var minutes) || minutes <= 0) { _main.Say("Enter the number of minutes."); return; }
        var without = SelectedFiles().Where(f => f.Info is not { HasGps: true }).ToList();
        var from = _files.Concat(_main.Other(_pane).Rows.Select(r => r.Record).OfType<FileRecord>().Where(r => r is { IsMedia: true, OnlineOnly: false })).ToList();
        int request = ++_request;
        var found = await Task.Run(() => { _main.Indexer.LoadInfo(from.Where(f => f.Info is null).ToList()); return Geo.Suggest(without, from, TimeSpan.FromMinutes(Math.Min(minutes, 1_000_000))); });
        if (request != _request || _closed.IsCancellationRequested) return;
        foreach (var x in found) _planned[x.File.Path] = new(x.File, PointOf(x.From), $"{x.From.Name}, taken {(x.Apart.TotalMinutes < 1 ? "within a minute" : x.Apart.TotalMinutes < 90 ? $"{x.Apart.TotalMinutes:F0} min apart" : $"{x.Apart.TotalHours:F1} hours apart")}");
        Redraw();
        _main.Say(found.Count == 0 ? $"No photo with a location was taken within {minutes:0.#} minutes." : $"{found.Count} of {without.Count} have a suggestion. Check the list, then choose Preview.");
    }

    void Clear_Click(object s, RoutedEventArgs e) { _planned.Clear(); Redraw(); }
    void PlanList_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || _main.Preview is not null) return;
        foreach (Planned p in PlanList.SelectedItems.Cast<Planned>().ToList()) _planned.Remove(p.File.Path);
        Redraw();
        e.Handled = true; // must not reach the Delete operation
    }

    void Preview_Click(object s, RoutedEventArgs e) => _main.Locate(_pane, _planned.Values.ToDictionary(p => p.File.Path, p => p.To, StringComparer.OrdinalIgnoreCase));

    // ---- towns ----

    async void Search_Changed(object s, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        if (_searching) return;
        var text = SearchBox.Text;
        var hits = await Task.Run(() => Places.Search(text));
        if (text != SearchBox.Text) return;
        SearchList.ItemsSource = hits;
        SearchPopup.IsOpen = hits.Count > 0;
    }

    void Search_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Down && SearchList.Items.Count > 0) { SearchList.SelectedIndex = 0; SearchList.UpdateLayout(); (SearchList.ItemContainerGenerator.ContainerFromIndex(0) as UIElement)?.Focus(); e.Handled = true; }
        else if (e.Key == Key.Enter && SearchList.Items.Count > 0) { GoTo((Place)SearchList.Items[0]!); e.Handled = true; }
        else if (e.Key == Key.Escape && SearchPopup.IsOpen) { SearchPopup.IsOpen = false; e.Handled = true; }
    }
    void SearchList_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter && SearchList.SelectedItem is Place p) { GoTo(p); e.Handled = true; } else if (e.Key == Key.Escape) { SearchPopup.IsOpen = false; SearchBox.Focus(); e.Handled = true; } }
    void Search_Click(object s, MouseButtonEventArgs e) { if (SearchList.SelectedItem is Place p) GoTo(p); }

    void GoTo(Place p)
    {
        _searching = true;
        SearchBox.Text = p.Full;
        _searching = false;
        SearchPopup.IsOpen = false;
        Surface.View.Center(p.Latitude, p.Longitude, 12);
        if (Mode == MapMode.Set) SetPoint(p.Latitude, p.Longitude);
        if (Surface.CircleTool) Surface.PlaceCircle(p.Latitude, p.Longitude);
        Surface.InvalidateVisual();
        Surface.Focus();
    }

    // ---- other buttons ----

    bool Filtered => _camera is not null || _since is not null || _until is not null;

    void Filter_Click(object s, RoutedEventArgs e)
    {
        var cameras = _files.Select(f => f.Info?.Camera).OfType<string>().Distinct().Order().ToList();
        var camera = new ComboBox { Width = 220, ItemsSource = cameras.Prepend("All cameras").ToList(), SelectedItem = _camera ?? "All cameras" };
        var (since, until) = (new DatePicker { SelectedDate = _since, Width = 220 }, new DatePicker { SelectedDate = _until, Width = 220 });
        var clear = new Button { Content = "Show everything", HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 8, 0, 0) };
        static TextBlock Label(string t) => new() { Text = t, Margin = new(0, 6, 0, 2) };
        var box = new Border { Background = System.Windows.Media.Brushes.White, BorderThickness = new(1), Padding = new(12), Child = new StackPanel { Children = { Label("Camera"), camera, Label("Taken from"), since, Label("Taken until"), until, clear } } };
        box.SetResourceReference(Border.BorderBrushProperty, "Line");
        void Apply() { _camera = camera.SelectedIndex <= 0 ? null : (string)camera.SelectedItem; (_since, _until) = (since.SelectedDate, until.SelectedDate); FilterButton.Content = Filtered ? "Filter: on ▾" : "Filter ▾"; Redraw(); }
        camera.SelectionChanged += (_, _) => Apply();
        since.SelectedDateChanged += (_, _) => Apply();
        until.SelectedDateChanged += (_, _) => Apply();
        clear.Click += (_, _) => { camera.SelectedIndex = 0; since.SelectedDate = until.SelectedDate = null; };
        new System.Windows.Controls.Primitives.Popup { PlacementTarget = FilterButton, StaysOpen = false, AllowsTransparency = true, Child = box, IsOpen = true };
    }

    void Base_Checked(object s, RoutedEventArgs e)
    {
        if (_main is null || !IsInitialized) return;
        Surface.Source = AerialTab.IsChecked == true ? TileSource.Aerial : _streets;
        CreditText.Text = Surface.Source.Credit;
        Surface.InvalidateVisual();
    }

    void Credit_Click(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(Surface.Source.CreditUrl) { UseShellExecute = true })?.Dispose();
    void ZoomIn_Click(object s, RoutedEventArgs e) => Surface.ZoomAt(Surface.ActualWidth / 2, Surface.ActualHeight / 2, 1);
    void ZoomOut_Click(object s, RoutedEventArgs e) => Surface.ZoomAt(Surface.ActualWidth / 2, Surface.ActualHeight / 2, -1);
    void Fit_Click(object s, RoutedEventArgs e) => Fit();
    void Close_Click(object s, RoutedEventArgs e) => _main.CloseMap();
}
