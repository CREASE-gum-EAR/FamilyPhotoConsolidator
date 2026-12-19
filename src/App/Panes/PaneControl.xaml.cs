using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>One side of the window: folder tree, file list, and a preview of the focused photo.</summary>
public partial class PaneControl : UserControl
{
    static readonly (string Key, string Title, string Binding, double Width, bool Shown)[] AllColumns =
    [
        ("Name", "Name", "", 190, true), ("Status", "Status", "StatusText", 130, true), ("GPS", "GPS", "GpsText", 150, true), ("Taken", "Taken", "TakenText", 125, true), ("Size", "Size", "SizeText", 65, true),
        ("MP", "Megapixels", "MpText", 75, true), ("Modified", "Modified", "ModifiedText", 130, true),
        ("Camera", "Camera", "CameraText", 130, true), ("Dimensions", "Dimensions", "DimensionsText", 100, false), ("Type", "Type", "TypeText", 60, false), ("Duration", "Duration", "DurationText", 70, false),
        ("Created", "Created", "CreatedText", 130, false), ("Rating", "Rating", "RatingText", 70, false), ("Keywords", "Keywords", "KeywordsText", 150, false), ("Folder", "Folder", "Folder", 220, false)
    ];

    readonly RowList _rows = [];
    ListCollectionView _view = null!;
    readonly Stack<string> _back = new(), _forward = new();
    MainWindow _main = null!;
    PaneState _state = null!;
    CancellationTokenSource _loading = new();
    FileSystemWatcher? _watcher;
    readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    Dictionary<string, (double Width, bool Shown)> _columns = [];
    List<string> _columnOrder = [];
    List<string>? _listed; // paths when showing a result list instead of a folder
    string _listTitle = "";
    Point _dragFrom;
    bool _dragReady, _building, _ready;

    public PaneControl() => InitializeComponent();

    public string? CurrentFolder { get; private set; }
    public bool ShowsList => _listed is not null;
    PreviewRows _showing;
    /// <summary>Which rows to show during a dry run. Makes no difference at other times.</summary>
    public PreviewRows Showing { get => _showing; set { _showing = value; if (_main?.Preview is not null) { _view.Refresh(); ExplainEmpty(); } } }
    public string? ShownPhoto => _photo;
    public IEnumerable<Row> Rows => _rows;
    public List<Row> Selected => List.SelectedItems.Cast<Row>().Where(r => !r.IsGhost).ToList();
    public ListView ListView => List;

    public void Start(MainWindow main, PaneState state)
    {
        (_main, _state) = (main, state);
        _view = new ListCollectionView(_rows) { Filter = Passes };
        _columnOrder = state.Columns.Select(c => c.Key).Where(k => AllColumns.Any(a => a.Key == k)).Concat(AllColumns.Select(c => c.Key)).Distinct().ToList();
        foreach (var c in AllColumns)
        {
            var saved = state.Columns.FirstOrDefault(s => s.Key == c.Key);
            _columns[c.Key] = saved is null ? (c.Width, c.Shown) : (Math.Max(40, saved.Width), saved.Visible);
        }
        if (state.ColumnLayout < 1)
        {
            // Columns saved before GPS moved beside Status get the new order and Status width once. Later changes by the user stay.
            _columnOrder.Remove("GPS");
            _columnOrder.Insert(_columnOrder.IndexOf("Status") + 1, "GPS");
            if (_columns["Status"].Width > 130) _columns["Status"] = (130, _columns["Status"].Shown);
            state.ColumnLayout = 1;
        }
        SizeSlider.Value = state.ThumbnailSize;
        PreviewRow.Height = new(Math.Max(60, state.PreviewHeight));
        List.ItemsSource = _view;
        _refresh.Tick += (_, _) => { _refresh.Stop(); if (!_main.IsChanging) Reload(); };
        ApplyView();
        ApplySort();
        BuildTree();
        _ready = true;
        var start = state.Folder;
        if (start is null || !Directory.Exists(start)) start = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        Go(Directory.Exists(start) ? start : @"C:\", false);
    }

    public void SaveState()
    {
        CaptureColumns();
        _state.Folder = CurrentFolder;
        _state.PreviewHeight = PreviewRow.ActualHeight;
        _state.ThumbnailSize = SizeSlider.Value;
        _state.Columns = _columnOrder.Select(k => new ColumnState(k, _columns[k].Width, _columns[k].Shown)).ToList();
        _watcher?.Dispose();
    }

    // ---- roles ----

    public void SetRole(string role, bool active, bool preview)
    {
        Role.Text = role;
        RoleBox.Background = role == "SOURCE" ? (Brush)FindResource("Accent") : role == "TARGET" ? (Brush)FindResource("AccentSoft") : Brushes.Transparent;
        Role.Foreground = role == "SOURCE" ? Brushes.White : (Brush)FindResource("Ink");
        Frame.BorderBrush = preview ? (Brush)FindResource("Warn") : active ? (Brush)FindResource("Accent") : (Brush)FindResource("Line");
    }

    // ---- navigation ----

    public void Go(string folder, bool remember = true)
    {
        try { folder = PathRules.Normalize(folder); } catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { _main.Say("That is not a valid folder."); return; }
        if (!Directory.Exists(folder)) { _main.Say($"Folder not found: {folder}"); PathBox.Text = CurrentFolder ?? ""; return; }
        if (remember && CurrentFolder is not null && !PathRules.Same(CurrentFolder, folder)) { _back.Push(CurrentFolder); _forward.Clear(); }
        CurrentFolder = folder;
        _listed = null;
        Reload();
        Watch();
        _main.PaneChanged(this);
    }

    /// <summary>Shows files from many folders as one list, for example "only in Takeout".</summary>
    public void ShowList(string title, IEnumerable<string> paths, bool selectAll)
    {
        _listed = paths.ToList();
        _listTitle = title;
        Reload();
        if (selectAll) List.SelectAll();
        _main.PaneChanged(this);
    }

    void Watch()
    {
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            _watcher = new FileSystemWatcher(CurrentFolder!) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler any = (_, _) => Dispatcher.BeginInvoke(() => { _refresh.Stop(); _refresh.Start(); });
            _watcher.Changed += any; _watcher.Created += any; _watcher.Deleted += any;
            _watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(() => { _refresh.Stop(); _refresh.Start(); });
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { } // F5 still works
    }

    public void Reload()
    {
        if (CurrentFolder is null) return;
        _loading.Cancel();
        _loading = new();
        var ct = _loading.Token;
        var keep = List.SelectedItems.Cast<Row>().Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var old = _rows.Where(r => r.Record is not null && !r.IsGhost).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
        _building = true;
        PathBox.Text = ShowsList ? $"[{_listTitle}]" : CurrentFolder;
        Dispatcher.BeginInvoke(() => { PathBox.CaretIndex = PathBox.Text.Length; PathBox.ScrollToEnd(); PathBox.ScrollToHorizontalOffset(double.MaxValue); }, DispatcherPriority.Background);
        string? error = null;
        var next = new List<Row>();
        try
        {
            if (_listed is not null)
                next.AddRange(_listed.Select(Scanner.Describe).Where(r => r is not null).Select(r => Reuse(r!)));
            else
            {
                foreach (var e in new DirectoryInfo(CurrentFolder).EnumerateFileSystemInfos())
                {
                    bool link = Scanner.IsLink(e);
                    if (e is DirectoryInfo d) { if (!Scanner.IsHiddenSystem(d) && (d.Attributes & FileAttributes.System) == 0) next.Add(new Row(d.FullName, true, null, _main.Thumbs) { Badge = link ? "Link" : FolderBadge(d.FullName) }); }
                    else if (e is FileInfo f && !link && !f.Name.Contains(PathRules.PartialMarker) && !f.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) && !f.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
                        next.Add(Reuse(Scanner.Describe(f)));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = e.Message; }
        _rows.ReplaceAll(next);
        ShowPreviewMarks();
        if (keep.Count > 0) foreach (var r in _rows.Where(r => keep.Contains(r.Path))) List.SelectedItems.Add(r);
        _building = false;
        EmptyText.Text = error ?? (next.Count == 0 ? "This folder is empty" : "");
        UpdateMarkButton();
        UpdateCount();

        var files = next.Where(r => r.Record is { IsMedia: true, Info: null }).ToList();
        if (files.Count > 0)
            Task.Run(() =>
            {
                foreach (var part in files.Chunk(40))
                {
                    if (ct.IsCancellationRequested) return;
                    try { _main.Indexer.LoadInfo(part.Select(r => r.Record!).ToList(), null, ct); } catch (OperationCanceledException) { return; }
                    Dispatcher.BeginInvoke(() => { foreach (var r in part) r.Changed(); }, DispatcherPriority.Background);
                }
                Dispatcher.BeginInvoke(() => { if (!ct.IsCancellationRequested && _state.SortColumn is not ("Name" or "Size" or "Modified" or "Created" or "Type")) _view.Refresh(); });
            }, ct);
        _main.PaneLoaded(this);

        Row Reuse(FileRecord r) => old.TryGetValue(r.Path, out var o) && o.Record!.Size == r.Size && o.Record.ModifiedUtc == r.ModifiedUtc ? o : new Row(r.Path, false, r, _main.Thumbs);
    }

    string? FolderBadge(string path)
    {
        var rules = _main.Rules;
        return rules.Protected.Any(p => PathRules.Same(p, path)) ? "Protected" : rules.Collections.Any(c => PathRules.Same(c, path)) ? "Collection" : null;
    }

    // ---- dry run drawing ----

    /// <summary>Draws the current dry run into this pane: ghosts, new names, files leaving, files left behind.</summary>
    public void ShowPreviewMarks()
    {
        foreach (var g in _rows.Where(r => r.IsGhost).ToList()) _rows.Remove(g);
        var preview = _main.Preview;
        foreach (var r in _rows)
        {
            if (preview is null) { r.SetPreview(Mark.None); continue; }
            var (mark, text, name) = preview.For(r.Path, r.IsFolder);
            r.SetPreview(mark, text, name, preview.ChangesFor(r.Path));
        }
        if (preview is not null && !ShowsList)
            foreach (var (path, isFolder, text, source) in preview.GhostsIn(CurrentFolder!))
            {
                var ghost = new Row(path, isFolder, source, _main.Thumbs);
                ghost.SetPreview(Mark.Ghost, text, null, preview.ChangesFor(path));
                _rows.Add(ghost);
            }
        if (_view.Filter is not null && (Showing != PreviewRows.All || preview is not null || FilterBox.Text.Length > 0)) _view.Refresh();
        ExplainEmpty();
        UpdateCount();
    }

    void ExplainEmpty() => EmptyText.Text = _rows.Count == 0 ? "This folder is empty" : _main.Preview is not null && Showing != PreviewRows.All && _view.IsEmpty ? "No such files in this folder" : "";

    // ---- list ----

    bool Passes(object o)
    {
        var r = (Row)o;
        if (_main.Preview is not null && (Showing == PreviewRows.Affected && r.Mark == Mark.None || Showing == PreviewRows.Attention && !r.NeedsAttention)) return false;
        return FilterBox.Text.Length == 0 || r.Contains(FilterBox.Text.Trim());
    }

    /// <summary>Swaps the whole contents with a single notification, so big folders load at once.</summary>
    sealed class RowList : ObservableCollection<Row>
    {
        public void ReplaceAll(IEnumerable<Row> rows)
        {
            Items.Clear();
            foreach (var r in rows) Items.Add(r);
            OnPropertyChanged(new("Count"));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    sealed class RowOrder(string column, bool descending) : IComparer
    {
        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int StrCmpLogicalW(string a, string b);

        public int Compare(object? x, object? y)
        {
            var (a, b) = ((Row)x!, (Row)y!);
            if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
            var (va, vb) = (a.SortValue(column), b.SortValue(column));
            int c = va is string sa && vb is string sb ? StrCmpLogicalW(sa, sb) : va.CompareTo(vb);
            if (c == 0) c = StrCmpLogicalW(a.ShownName, b.ShownName);
            return descending ? -c : c;
        }
    }

    void ApplySort() => _view.CustomSort = new RowOrder(_state.SortColumn, _state.SortDescending);

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } col }) return;
        var key = col.GetValue(TagProperty) as string ?? "Name";
        _state.SortDescending = _state.SortColumn == key && !_state.SortDescending;
        _state.SortColumn = key;
        ApplySort();
    }

    public bool Hides(string column) => !_columns[column].Shown;
    public void ShowColumns(IEnumerable<string> keys)
    {
        CaptureColumns();
        foreach (var k in keys) _columns[k] = (_columns[k].Width, true);
        ApplyView();
    }

    void CaptureColumns()
    {
        if (List.View is not GridView g) return;
        var shown = g.Columns.Select(c => (Key: (string)c.GetValue(TagProperty), c.ActualWidth)).ToList();
        foreach (var (k, w) in shown) if (w > 0) _columns[k] = (w, true);
        _columnOrder = shown.Select(s => s.Key).Concat(_columnOrder).Distinct().ToList();
    }

    void ApplyView()
    {
        if (_state.Thumbnails)
        {
            CaptureColumns();
            var panel = new FrameworkElementFactory(typeof(TilePanel));
            panel.SetBinding(TilePanel.TileProperty, new Binding("Value") { Source = SizeSlider });
            List.View = null;
            List.ItemsPanel = new ItemsPanelTemplate(panel);
            List.ItemTemplate = (DataTemplate)Resources["Tile"];
            ScrollViewer.SetCanContentScroll(List, true);
            ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);
            List.ItemContainerStyle = new Style(typeof(ListViewItem)) { Setters = { new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch), new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Stretch) } };
        }
        else
        {
            List.ItemTemplate = null;
            List.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Auto);
            List.ItemContainerStyle = new Style(typeof(ListViewItem)) { Setters = { new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch), new Setter(HeightProperty, double.NaN) } };
            var g = new GridView { AllowsColumnReorder = true };
            foreach (var key in _columnOrder.Where(k => _columns[k].Shown))
            {
                var c = AllColumns.First(a => a.Key == key);
                var col = new GridViewColumn { Header = c.Title, Width = _columns[key].Width };
                if (key == "Name") col.CellTemplate = (DataTemplate)Resources["NameCell"];
                else
                {
                    var text = new FrameworkElementFactory(typeof(TextBlock));
                    if (Row.Columns.Any(x => x.Column == key))
                    {
                        // New value first, then the old one struck through, as in the dry run of a rename.
                        var now = new FrameworkElementFactory(typeof(Run));
                        now.SetBinding(Run.TextProperty, new Binding(c.Binding) { Mode = BindingMode.OneWay });
                        var was = new FrameworkElementFactory(typeof(Run));
                        was.SetBinding(Run.TextProperty, new Binding($"Was[{key}]") { Mode = BindingMode.OneWay });
                        was.SetValue(Inline.TextDecorationsProperty, TextDecorations.Strikethrough);
                        was.SetValue(TextElement.ForegroundProperty, FindResource("Quiet"));
                        text.AppendChild(now); text.AppendChild(was);
                    }
                    else text.SetBinding(TextBlock.TextProperty, new Binding(c.Binding) { Mode = BindingMode.OneWay });
                    text.SetBinding(OpacityProperty, new Binding("Fade"));
                    text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
                    if (key == "Status")
                    {
                        // For a rename this column holds the old name, struck through, right beside the new one.
                        var style = new Style(typeof(TextBlock));
                        style.Triggers.Add(new DataTrigger { Binding = new Binding("Mark"), Value = Mark.Renamed, Setters = { new Setter(TextBlock.TextDecorationsProperty, TextDecorations.Strikethrough) } });
                        text.SetValue(StyleProperty, style); text.SetValue(TextBlock.ForegroundProperty, FindResource("Warn")); text.SetBinding(ToolTipProperty, new Binding("StatusText") { Mode = BindingMode.OneWay });
                    }
                    if (key == "GPS")
                    {
                        text.SetBinding(ToolTipProperty, new Binding("GpsHint") { Mode = BindingMode.OneWay });
                        // A photo or video with no location says "none" in red.
                        var style = new Style(typeof(TextBlock));
                        style.Triggers.Add(new DataTrigger { Binding = new Binding("GpsMissing"), Value = true, Setters = { new Setter(TextBlock.ForegroundProperty, FindResource("Danger")) } });
                        text.SetValue(StyleProperty, style);
                    }
                    if (key == "Taken") text.SetBinding(ToolTipProperty, new Binding("TakenHint") { Mode = BindingMode.OneWay });
                    col.CellTemplate = new DataTemplate { VisualTree = text };
                }
                col.SetValue(TagProperty, key);
                g.Columns.Add(col);
            }
            List.View = g;
        }
        ViewButton.Content = _state.Thumbnails ? "Details" : "Thumbnails";
        SizeSlider.IsEnabled = _state.Thumbnails;
    }

    void UpdateCount()
    {
        var sel = Selected;
        var files = _rows.Where(r => !r.IsGhost && !r.IsFolder).ToList();
        CountText.Text = sel.Count > 0 ? $"{sel.Count} selected, {Row.FormatSize(sel.Sum(r => r.Record?.Size ?? 0))}" : $"{files.Count} files, {Row.FormatSize(files.Sum(r => r.Record?.Size ?? 0))}";
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_building) return;
        UpdateCount();
        if (List.SelectedItems.Count > 0) _main.SetActive(this);
        var row = e.AddedItems.Count > 0 ? (Row?)e.AddedItems[^1] : List.SelectedItem as Row;
        if (row is { IsFolder: false, IsGhost: false })
        {
            ShowPhoto(row.Path);
            if (row.MatchPath is { } m) _main.Other(this).ShowMatch(m, "Matching file");
            else _main.Other(this).ClearMatch();
        }
        _main.UpdateButtons();
        _main.SelectionMade(this);
    }

    void List_Focus(object sender, KeyboardFocusChangedEventArgs e) => _main.SetActive(this);

    void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject) is { } d && ItemsControl.ContainerFromElement(List, d) is not null) Open(List.SelectedItem as Row);
    }

    void Open(Row? r)
    {
        if (r is null || r.IsGhost) return;
        if (r.IsFolder) Go(r.Path);
        else OpenOutside(r.Path);
    }

    static void OpenOutside(string path)
    {
        // Only photos and videos: double-clicking must never start a program.
        if (FileTypes.KindOf(path) is MediaKind.Photo or MediaKind.Raw or MediaKind.Video)
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); } catch (System.ComponentModel.Win32Exception) { }
    }

    void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Open(List.SelectedItem as Row); e.Handled = true; }
        else if (e.Key == Key.Back) { Up_Click(this, e); e.Handled = true; }
    }

    /// <returns>How many are selected; files hidden by the filter are not.</returns>
    public int SelectPaths(IReadOnlyCollection<string> paths)
    {
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _building = true; // one update at the end, not one for every file
        List.SelectedItems.Clear();
        foreach (var r in _view.Cast<Row>().Where(r => !r.IsGhost && set.Contains(r.Path)).ToList()) List.SelectedItems.Add(r);
        _building = false;
        UpdateCount();
        if (List.SelectedItem is Row first)
        {
            List.ScrollIntoView(first);
            _main.SetActive(this);
            if (!first.IsFolder) ShowPhoto(first.Path);
        }
        _main.UpdateButtons();
        _main.SelectionMade(this);
        return List.SelectedItems.Count;
    }

    /// <summary>Scrolls to a file and shows it, without changing the selection.</summary>
    public void Reveal(string path)
    {
        if (_rows.FirstOrDefault(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } r) List.ScrollIntoView(r);
        ShowPhoto(path);
    }

    public void FocusList() { List.Focus(); }

    // ---- drag and drop between panes: always goes through a dry run ----

    void List_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = e.GetPosition(List);
        _dragReady = e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListViewItem { IsSelected: true };
        // Keep a multiple selection while starting a drag from it.
    }

    void List_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_dragReady) return;
        var d = e.GetPosition(List) - _dragFrom;
        if (Math.Abs(d.X) < 8 && Math.Abs(d.Y) < 8 || Selected.Count == 0) return;
        _dragReady = false;
        DragDrop.DoDragDrop(List, new DataObject("fpc-pane", this), DragDropEffects.Copy | DragDropEffects.Move);
    }

    void List_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData("fpc-pane") is PaneControl from && from != this)
            Dispatcher.BeginInvoke(() => _main.Transfer(from, (e.KeyStates & DragDropKeyStates.ControlKey) == 0));
        e.Handled = true;
    }

    // ---- preview area ----

    int _photoRequest;
    string? _photo;

    static readonly Color PreviewNormal = Color.FromRgb(0x20, 0x26, 0x2D), MatchGreen = Color.FromRgb(0x1F, 0x5C, 0x33), MatchFlash = Color.FromRgb(0x3C, 0xB0, 0x5E);
    string? _match; // the matching file from the other pane, while it is shown here

    /// <summary>Shows the file that matches the one focused in the other pane, and draws attention to it:
    /// the preview flashes green twice and stays green, with a button to go to the file.</summary>
    public void ShowMatch(string path, string note)
    {
        bool already = _match is not null;
        ShowPhoto(path, note);
        _match = path;
        GoToMatchButton.Visibility = Visibility.Visible;
        if (already) { PreviewBack.Color = MatchGreen; return; } // stepping through matches: stay green without flashing each time
        var flash = new System.Windows.Media.Animation.ColorAnimationUsingKeyFrames { FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd };
        double t = 0;
        foreach (var c in new[] { MatchFlash, PreviewNormal, MatchFlash, PreviewNormal, MatchGreen })
            flash.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteColorKeyFrame(c, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t += 220))));
        flash.KeyFrames.Insert(0, new System.Windows.Media.Animation.DiscreteColorKeyFrame(MatchFlash, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
        PreviewBack.BeginAnimation(SolidColorBrush.ColorProperty, flash);
    }

    /// <summary>When the other pane moves to a file with no match, this preview goes back to its own focused file.</summary>
    public void ClearMatch()
    {
        if (_match is null) return;
        if (List.SelectedItem is Row { IsFolder: false, IsGhost: false } r) ShowPhoto(r.Path);
        else { EndMatch(); ++_photoRequest; _photo = null; PreviewImage.Source = null; PreviewText.Text = ""; Player.Stop(); Player.Source = null; Player.Visibility = PlayButton.Visibility = Visibility.Hidden; }
    }

    void EndMatch()
    {
        _match = null;
        GoToMatchButton.Visibility = Visibility.Hidden;
        PreviewBack.BeginAnimation(SolidColorBrush.ColorProperty, null);
        PreviewBack.Color = PreviewNormal;
    }

    void GoToMatch_Click(object sender, RoutedEventArgs e)
    {
        if (_match is not { } file) return;
        if (_main.Preview is not null) { _main.Say("Finish or cancel the preview first."); return; }
        if (!File.Exists(file)) { _main.Say($"The matching file is no longer there: {file}"); return; }
        Go(Path.GetDirectoryName(file)!);
        SelectPaths([file]);
        ShowPhoto(file);
        FocusList();
    }

    public void ShowPhoto(string path, string? note = null)
    {
        EndMatch();
        int request = ++_photoRequest;
        _photo = path;
        Player.Stop(); Player.Source = null; Player.Visibility = Visibility.Hidden;
        bool video = FileTypes.KindOf(path) == MediaKind.Video;
        PlayButton.Visibility = video ? Visibility.Visible : Visibility.Hidden;
        Task.Run(() =>
        {
            var rec = Scanner.Describe(path);
            System.Windows.Media.Imaging.BitmapSource? img = null;
            if (rec is { OnlineOnly: false })
            {
                _main.Indexer.LoadInfo([rec]);
                if (rec.IsMedia) img = Imaging.Load(path, 1600, rec.Info?.Orientation ?? 1);
            }
            Dispatcher.BeginInvoke(() =>
            {
                if (request != _photoRequest) return;
                PreviewImage.Source = img;
                PreviewText.Text = rec is null ? "File not found" : Describe(rec, note);
            });
        });
    }

    static string Describe(FileRecord r, string? note)
    {
        var row = new Row(r.Path, false, r, null!);
        var lines = new List<string?> { note, r.Name, r.Folder, "" };
        void Add(string label, string? v) { if (!string.IsNullOrEmpty(v)) lines.Add($"{label}: {v}"); }
        Add("Taken", row.TakenText); Add("Date source", row.TakenHint); Add("Size", $"{row.SizeText}  {row.DimensionsText}  {row.MpText}".Trim());
        Add("Camera", row.CameraText); Add("Lens", r.Info?.Lens); Add("Length", row.DurationText); Add("GPS", row.GpsHint?.Replace("\n", "  ")); Add("Title", r.Info?.Title);
        Add("Rating", row.RatingText); Add("Keywords", row.KeywordsText); Add("Modified", row.ModifiedText); Add("Problem", r.Info?.Error); Add("DAMAGED", r.Info?.Damage);
        if (r.OnlineOnly) lines.Add("Online only; not downloaded, so there is no preview.");
        return string.Join('\n', lines.Where(l => l is not null));
    }

    void Preview_Click(object sender, MouseButtonEventArgs e)
    {
        if (_photo is null || PreviewImage.Source is null) return;
        var path = _photo;
        var orientation = MetadataReader.Read(Scanner.Describe(path)!).Orientation;
        var w = new Window
        {
            Title = path, Background = Brushes.Black, WindowState = WindowState.Maximized, Owner = _main, ShowInTaskbar = false,
            Content = new Image { Source = Imaging.Load(path, 4096, orientation), Stretch = Stretch.Uniform }
        };
        w.MouseLeftButtonUp += (_, _) => w.Close();
        w.KeyDown += (_, k) => { if (k.Key == Key.Escape) w.Close(); };
        w.Show();
    }

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_photo is null) return;
        Player.Source = new Uri(_photo);
        Player.Visibility = Visibility.Visible;
        PlayButton.Visibility = Visibility.Hidden;
        Player.Play();
    }

    void Player_Failed(object? sender, ExceptionRoutedEventArgs e)
    {
        Player.Visibility = Visibility.Hidden;
        PlayButton.Visibility = Visibility.Visible;
        _main.Say("Windows cannot play this video here. Double-click the file to open it in your video player.");
    }

    // ---- folder tree ----

    sealed class Node(string path, string title)
    {
        public string Path { get; } = path;
        public override string ToString() => title;
    }

    void BuildTree()
    {
        void Root(string path, string title) { if (Directory.Exists(path)) Tree.Items.Add(Branch(new(path, title))); }
        Root(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Pictures");
        Root(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Home");
        if (Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } od) Root(od, "OneDrive");
        foreach (var d in DriveInfo.GetDrives())
        {
            string title = d.Name.TrimEnd('\\');
            try { if (!d.IsReady) continue; if (d.VolumeLabel.Length > 0) title += $" {d.VolumeLabel}"; } catch (IOException) { continue; }
            Tree.Items.Add(Branch(new(d.Name, title)));
        }
    }

    static TreeViewItem Branch(Node n)
    {
        var item = new TreeViewItem { Header = n };
        item.Items.Add(null); // filled on first opening
        item.Expanded += Expand;
        return item;
    }

    static void Expand(object sender, RoutedEventArgs e)
    {
        var item = (TreeViewItem)sender;
        if (e.OriginalSource != item) return;
        item.Items.Clear();
        try
        {
            foreach (var d in new DirectoryInfo(((Node)item.Header).Path).EnumerateDirectories().Where(d => !Scanner.IsHiddenSystem(d) && (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 && !Scanner.IsLink(d)).OrderBy(d => d.Name))
                item.Items.Add(Branch(new(d.FullName, d.Name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void Tree_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_ready && e.NewValue is TreeViewItem { Header: Node n }) Go(n.Path);
    }

    // ---- small buttons ----

    void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    void Forward_Click(object sender, RoutedEventArgs e) => GoForward();
    public void GoBack()
    {
        if (ShowsList) { Go(CurrentFolder!, false); return; }
        if (_back.Count == 0) return;
        _forward.Push(CurrentFolder!);
        Go(_back.Pop(), false);
    }
    public void GoForward() { if (_forward.Count > 0) { _back.Push(CurrentFolder!); Go(_forward.Pop(), false); } }
    void Up_Click(object sender, RoutedEventArgs e) { if (ShowsList) Go(CurrentFolder!, false); else if (Path.GetDirectoryName(CurrentFolder!) is { } p) Go(p); }
    void PathBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { Go(PathBox.Text.Trim().Trim('"')); e.Handled = true; } }
    void Filter_Changed(object sender, TextChangedEventArgs e) { if (_ready) _view.Refresh(); }
    void View_Click(object sender, RoutedEventArgs e) { _state.Thumbnails = !_state.Thumbnails; ApplyView(); }
    void Size_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) { }

    void UpdateMarkButton()
    {
        var rules = _main.Rules;
        MarkButton.Content = rules.IsProtected(CurrentFolder!) ? "🔒 Protected ▾" : rules.CollectionOf(CurrentFolder!) is not null ? "★ Collection ▾" : "Mark folder ▾";
        MarkButton.IsEnabled = !ShowsList;
    }

    void Mark_Click(object sender, RoutedEventArgs e)
    {
        var rules = _main.Rules;
        var m = new ContextMenu { PlacementTarget = MarkButton };
        void Item(string text, FolderMark mark, IReadOnlyList<string> marked)
        {
            var owner = marked.FirstOrDefault(p => PathRules.IsUnder(CurrentFolder!, p));
            bool here = owner is not null && PathRules.Same(owner, CurrentFolder!);
            var i = new MenuItem { Header = owner is null || here ? text : $"{text} (set on {owner})", IsChecked = owner is not null, IsEnabled = owner is null || here };
            i.Click += (_, _) => _main.ToggleMark(CurrentFolder!, mark, !here);
            m.Items.Add(i);
        }
        Item("Collection: check for duplicates, warn before changes", FolderMark.Collection, rules.Collections);
        Item("Protected: never change anything in here", FolderMark.Protected, rules.Protected);
        m.IsOpen = true;
    }

    void Columns_Click(object sender, RoutedEventArgs e)
    {
        CaptureColumns();
        var m = new ContextMenu { PlacementTarget = (UIElement)sender };
        foreach (var c in AllColumns.Where(c => c.Key != "Name"))
        {
            var i = new MenuItem { Header = c.Title, IsCheckable = true, IsChecked = _columns[c.Key].Shown, StaysOpenOnClick = true };
            i.Click += (_, _) => { CaptureColumns(); _columns[c.Key] = (_columns[c.Key].Width, i.IsChecked); if (!_state.Thumbnails) ApplyView(); };
            m.Items.Add(i);
        }
        m.IsOpen = true;
    }

    void Select_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)sender };
        void Item(string text, Func<Row, bool> which, bool needsCheck = false)
        {
            var i = new MenuItem { Header = text };
            i.Click += (_, _) =>
            {
                int waiting = needsCheck ? _rows.Count(r => r.Record?.IsMedia == true && !r.BadgeChecked) : 0;
                if (waiting > 0) _main.Say(_main.Rules.Collections.Count == 0 ? "Mark a folder as a Collection first." : $"{waiting} file(s) have not been compared with your collections yet, so they were not selected.");
                _building = true;
                List.SelectedItems.Clear();
                foreach (var r in _view.Cast<Row>().Where(r => !r.IsGhost && which(r)).ToList()) List.SelectedItems.Add(r);
                _building = false;
                _main.SetActive(this);
                UpdateCount();
                _main.UpdateButtons();
                _main.SelectionMade(this);
            };
            m.Items.Add(i);
        }
        Item("Everything shown", _ => true);
        Item("All files not in a collection", r => !r.IsFolder && r.BadgeChecked && r.BadgeLevel == MatchLevel.None && r.Record?.IsMedia == true, true);
        Item("All files already in a collection", r => r.BadgeLevel >= MatchLevel.CompressedCopy, true);
        Item("Photos only", r => r.Record?.Kind is MediaKind.Photo or MediaKind.Raw);
        Item("Videos only", r => r.Record?.Kind == MediaKind.Video);
        Item("Nothing", _ => false);
        m.IsOpen = true;
    }
}
