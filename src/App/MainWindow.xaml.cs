using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

public partial class MainWindow : Window
{
    readonly StateStore _store;
    readonly AppState _state;
    readonly Catalog _catalog;
    readonly ITrash _trash = new Trash();
    readonly Planner _planner;
    readonly Executor _executor;
    readonly DuplicateAlerts _alerts;
    readonly OverlayWindow _overlay;
    PaneControl _active;
    CancellationTokenSource? _work;
    bool _paused;

    public Indexer Indexer { get; }
    public ThumbnailLoader Thumbs { get; } = new();
    public FolderRules Rules { get; private set; }
    public PreviewModel? Preview { get; private set; }
    /// <summary>True while files are being changed; panes wait with refreshing until it is over.</summary>
    public bool IsChanging { get; private set; }

    public MainWindow(StateStore store)
    {
        _store = store;
        _state = store.Load();
        _catalog = new Catalog(store.CatalogPath);
        store.BackupDaily(_catalog);
        Indexer = new(_catalog) { Strictness = _state.Strictness };
        _planner = new(Indexer, _trash);
        _executor = new(_catalog, _trash);
        _alerts = new(Indexer);
        Rules = _catalog.Rules();
        InitializeComponent();
        FontSize = _state.FontSize;
        (Width, Height) = (_state.Width, _state.Height);
        if (!double.IsNaN(_state.Left) && OnScreen(_state.Left, _state.Top)) (Left, Top) = (_state.Left, _state.Top); else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (_state.Maximized) WindowState = WindowState.Maximized;
        _active = LeftPane;
        _overlay = null!;
        Show();
        _overlay = new OverlayWindow(this, _state);
        LeftPane.Start(this, _state.LeftPane);
        RightPane.Start(this, _state.RightPane);
        _background.Tick += (_, _) => { _background.Stop(); _ = RunBackground(); };
        PreviewRows = _state.PreviewRows;
        SetActive(LeftPane);
        Idle();
        ListCollections();
        RefreshUndoSize();
        Task.Run(Places.Load).ContinueWith(_ => Dispatcher.BeginInvoke(() => { foreach (var r in LeftPane.Rows.Concat(RightPane.Rows)) r.Changed(nameof(Row.GpsText)); }));
        Dispatcher.BeginInvoke(OfferInterrupted, DispatcherPriority.Loaded);
    }

    public static bool OnScreen(double left, double top) =>
        left > SystemParameters.VirtualScreenLeft - 50 && top > SystemParameters.VirtualScreenTop - 20 &&
        left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100;

    public PreviewRows PreviewRows { get => _state.PreviewRows; set => _state.PreviewRows = LeftPane.Showing = RightPane.Showing = value; }

    /// <summary>Opens the comparison window over whatever is open, which stays as it is.</summary>
    public void Compare(IReadOnlyList<string> paths) => new CompareWindow(this, _overlay.IsVisible ? _overlay : this, paths).Show();

    bool Busy => _work is not null;
    public PaneControl Other(PaneControl p) => p == LeftPane ? RightPane : LeftPane;

    // ---- status bar ----

    public void Say(string text) => StatusText.Text = text;

    void Idle()
    {
        if (Preview is not null) { Say("PREVIEW: nothing has changed yet. Confirm or cancel in the floating window."); StatusBar.SetResourceReference(Border.BackgroundProperty, "WarnSoft"); }
        else { Say("Ready. Select files in either pane, then choose an operation."); StatusBar.Background = System.Windows.Media.Brushes.White; }
    }

    void ShowProgress(string text, int done, int total)
    {
        Say(total > 0 ? $"{text}: {done} of {total}" : text);
        (Bar.Maximum, Bar.Value, Bar.IsIndeterminate) = (Math.Max(1, total), done, total == 0);
    }

    /// <summary>Runs slow work off the window's thread, with progress and cancel in the status bar.</summary>
    async Task<T?> Work<T>(string title, Func<IProgress<Progress>, CancellationToken, T> job) where T : class
    {
        if (Busy) return null;
        PauseBackground();
        _work = new();
        Bar.Visibility = CancelB.Visibility = Visibility.Visible;
        ShowProgress(title, 0, 0);
        UpdateButtons();
        var progress = new Progress<Progress>(p => { if (_work is not null) ShowProgress(p.Text, p.Done, p.Total); });
        try { return await Task.Run(() => job(progress, _work.Token)); }
        catch (Exception e) when (e is OperationCanceledException or AggregateException { InnerException: OperationCanceledException }) { _message = "Cancelled. Nothing was changed."; return null; }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or AggregateException)
        {
            _message = (e is AggregateException a ? a.InnerException ?? a : e).Message;
            MessageBox.Show(this, _message, "Family Photo Consolidator", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        finally
        {
            _work.Dispose();
            _work = null;
            Bar.Visibility = CancelB.Visibility = PauseB.Visibility = Visibility.Hidden;
            Idle();
            if (_message is not null) { Say(_message); _message = null; }
            UpdateButtons();
            ScheduleBackground(2);
        }
    }
    string? _message;

    void Cancel_Click(object sender, RoutedEventArgs e) { _work?.Cancel(); if (_paused) TogglePause(); }
    void Pause_Click(object sender, RoutedEventArgs e) => TogglePause();
    void TogglePause()
    {
        _paused = !_paused;
        if (_paused) _executor.Pause(); else _executor.Continue();
        PauseB.Content = _paused ? "Continue" : "Pause";
        if (_paused) Say("Paused after the current file.");
    }

    // ---- roles and buttons ----

    public void SetActive(PaneControl p)
    {
        _active = p;
        bool any = p.Selected.Count > 0;
        foreach (var pane in new[] { LeftPane, RightPane })
            pane.SetRole(!any ? (pane == LeftPane ? "LEFT" : "RIGHT") : pane == p ? "SOURCE" : "TARGET", pane == p, Preview is not null);
    }

    public void UpdateButtons()
    {
        SetActive(_active);
        bool free = !Busy && Preview is null, some = free && _active.Selected.Count > 0;
        foreach (var b in new[] { CopyB, MoveB, SortB, RenameB, DeleteB, TagsB, DateB }) b.IsEnabled = some;
        FindB.IsEnabled = MapB.IsEnabled = free;
        FolderB.IsEnabled = free && !_active.ShowsList;
        UndoB.IsEnabled = ClearUndoB.IsEnabled = free;
        bool right = _active == LeftPane;
        CopyB.Content = right ? "Copy →" : "← Copy";
        MoveB.Content = right ? "Move →" : "← Move";
    }

    public void PaneChanged(PaneControl p) { if (p.CurrentFolder is not null) UpdateButtons(); }
    public void PaneLoaded(PaneControl p) { ListFolders(p.ShowsList ? [] : [p.CurrentFolder]); if (p == _mapFor) _map?.MarkRows(); }
    public void SelectionMade(PaneControl p) { if (p == _mapFor) _map?.PaneSelected(); }

    void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) { if (e.Key == Key.Escape) _active.FocusList(); return; }
        if (_map is { IsKeyboardFocusWithin: true }) return; // the map has its own keys
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        Button? b = key switch { Key.F5 => CopyB, Key.F6 => MoveB, Key.F2 => RenameB, Key.F7 => FolderB, Key.Delete => DeleteB, Key.Z when ctrl => UndoB, _ => null };
        if (b is not null) { if (b.IsEnabled) b.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); e.Handled = true; }
        else if (key == Key.R && ctrl) { LeftPane.Reload(); RightPane.Reload(); ListCollections(); e.Handled = true; }
        else if (key == Key.Tab && _map is null && Keyboard.FocusedElement is ListViewItem or ListView) { Other(_active).FocusList(); SetActive(Other(_active)); UpdateButtons(); e.Handled = true; }
        else if (alt && key == Key.Left) { _active.GoBack(); e.Handled = true; }
        else if (alt && key == Key.Right) { _active.GoForward(); e.Handled = true; }
    }

    // ---- operations ----

    void Copy_Click(object s, RoutedEventArgs e) => Transfer(_active, false);
    void Move_Click(object s, RoutedEventArgs e) => Transfer(_active, true);

    string Side(PaneControl p) => p == LeftPane ? "left" : "right";

    public async void Transfer(PaneControl from, bool move)
    {
        if (Busy || Preview is not null || from.Selected.Count == 0) return;
        var target = Other(from);
        if (target.ShowsList) { Say("Open the folder to copy into in the other pane first."); return; }
        var (paths, to, rules) = (Paths(from), target.CurrentFolder!, Rules);
        ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Transfer(paths, to, move, rules, p, ct)), from);
    }

    static List<string> Paths(PaneControl p) => p.Selected.Select(r => r.Path).ToList();

    async void Delete_Click(object s, RoutedEventArgs e)
    {
        var (pane, paths, rules) = (_active, Paths(_active), Rules);
        ShowPlan(await Work("Working out the dry run", (_, ct) => _planner.Delete(paths, rules, ct)), pane);
    }

    public async void DeletePaths(List<string> paths)
    {
        _overlay.Finish();
        var rules = Rules;
        ShowPlan(await Work("Working out the dry run", (_, ct) => _planner.Delete(paths, rules, ct)), _active);
    }

    void Sort_Click(object s, RoutedEventArgs e)
    {
        var (pane, paths, to) = (_active, Paths(_active), Other(_active).ShowsList ? null : Other(_active).CurrentFolder);
        Forms.Sort(_overlay, _state, _store, to, async (options, target, move) =>
        {
            var rules = Rules;
            ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Sort(paths, target, options, move, rules, p, ct)), pane);
        });
    }

    void Rename_Click(object s, RoutedEventArgs e)
    {
        var (pane, paths) = (_active, Paths(_active));
        Forms.Rename(_overlay, _state, _store, async o =>
        {
            var rules = Rules;
            ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Rename(paths, o, rules, p, ct)), pane);
        });
    }

    void Flatten()
    {
        var (pane, paths, to) = (_active, Paths(_active), Other(_active).ShowsList ? null : Other(_active).CurrentFolder);
        async void Go(string? target, bool move)
        {
            _overlay.Finish();
            var rules = Rules;
            ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Flatten(paths, target, move, rules, p, ct)), pane);
        }
        _overlay.Present("Flatten", Text($"Bring all files in the subfolders of the selected folder(s) into one folder.\n\nIn place: up into each selected folder itself.\nOther pane: into {to ?? "(open a folder there first)"}."), null,
            OverlayWindow.Button("Cancel", _overlay.Finish),
            OverlayWindow.Button("Copy to other pane", () => Go(to, false), enabled: to is not null),
            OverlayWindow.Button("Move to other pane", () => Go(to, true), enabled: to is not null),
            OverlayWindow.Button("In place", () => Go(null, true), true));
    }

    async void Tags_Click(object s, RoutedEventArgs e)
    {
        var (pane, paths) = (_active, Paths(_active));
        var now = await Work("Reading tags", (p, ct) => _planner.ReadTags(paths, true, p, ct));
        if (now is not null) EditForms.Tags(_overlay, now.Files, now.States, now.KnownKeywords, o => Edit(pane, paths, o));
    }

    async void Date_Click(object s, RoutedEventArgs e)
    {
        var (pane, paths) = (_active, Paths(_active));
        var now = await Work("Reading dates", (p, ct) => _planner.ReadTags(paths, false, p, ct));
        if (now is not null) EditForms.Date(_overlay, now.Files, _state, o => Edit(pane, paths, o));
    }

    async void Edit(PaneControl pane, List<string> paths, EditOptions o)
    {
        var rules = Rules;
        ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Edit(paths, o, rules, p, ct)), pane);
    }

    /// <summary>Gives the suggested best copy what only the others know.</summary>
    public async void AddMissingTags(List<string> from, string to)
    {
        _overlay.Finish();
        var rules = Rules;
        ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.AddMissingTags(from, to, rules, p, ct)), _active);
    }

    async void Upgrade()
    {
        var (pane, paths, rules) = (_active, Paths(_active), Rules);
        var films = await Work("Looking for DVDs", (p, ct) => _planner.DvdFilms(paths, ct));
        if (films is null) return;
        async void Go(IReadOnlyCollection<Dvd.Film>? chosen) => ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Upgrade(paths, rules, chosen, p, ct)), pane);
        // A DVD with one film leaves nothing to choose.
        if (films.GroupBy(f => f.Film.Dvd, StringComparer.OrdinalIgnoreCase).All(g => g.Count() == 1)) Go(null); else EditForms.Films(_overlay, films, Go);
    }

    void Takeout()
    {
        var (pane, paths, other) = (_active, Paths(_active), Other(_active));
        if (other.ShowsList) { Say("Open the folder with your photos in the other pane first."); return; }
        var to = other.CurrentFolder!;
        EditForms.Takeout(_overlay, paths.Count, to, _state, async (replace, favorites, zone, times) =>
        {
            var rules = Rules;
            ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.ImportTakeout(paths, to, replace, favorites, zone, times, rules, p, ct)), other);
        });
    }

    // ---- map: covers the pane opposite the photos, which stays exactly as it was underneath ----

    MapPanel? _map;
    PaneControl? _mapFor;

    void Map_Click(object s, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)s };
        foreach (var (text, mode, tip) in new[] { ("Show on map", MapMode.Show, "See where the photos were taken"), ("Find GPS outliers", MapMode.Outliers, "Flag locations that look wrong"), ("Set location", MapMode.Set, "Set, move, copy or remove locations") })
        {
            var i = new MenuItem { Header = text, ToolTip = tip };
            i.Click += (_, _) => OpenMap(mode);
            m.Items.Add(i);
        }
        m.IsOpen = true;
    }

    async void OpenMap(MapMode mode)
    {
        if (_map is not null) { _map.Mode = mode; return; }
        var pane = _active;
        bool folders = pane.Selected.Any(r => r.IsFolder);
        var paths = pane.Selected.Count > 0 ? Paths(pane) : pane.Rows.Where(r => !r.IsFolder && !r.IsGhost).Select(r => r.Path).ToList();
        var files = await Work("Reading locations", (p, ct) => { var f = Collect(paths, ct).Where(x => x.IsMedia).ToList(); Indexer.LoadInfo(f, p, ct); return f; });
        if (files is null || _map is not null) return;
        if (files.Count == 0) { Say("There are no photos or videos to show. Select some, or a folder that has them."); return; }
        // Photos inside selected folders are listed, so that they can be picked from the map.
        if (folders) pane.ShowList("Photos on the map", files.Select(f => f.Path), true);
        var other = Other(pane);
        _mapFor = pane;
        _map = new MapPanel(this, pane, files, mode, Path.Combine(_store.Folder, "Cache", "map"), _state.StreetMapUrl);
        Grid.SetColumn(_map, Grid.GetColumn(other));
        Panes.Children.Add(_map);
        other.Visibility = Visibility.Hidden; // keeps its folder, scroll position and selection
        SetActive(pane);
        _map.PaneSelected();
    }

    public void CloseMap()
    {
        if (_map is null) return;
        var map = _map;
        _map = null;
        map.Shut();
        Panes.Children.Remove(map);
        Other(_mapFor!).Visibility = Visibility.Visible;
        _mapFor!.FocusList();
        _mapFor = null;
        UpdateButtons();
    }

    public async void Locate(PaneControl pane, Dictionary<string, (double Lat, double Lon)?> where)
    {
        var rules = Rules;
        ShowPlan(await Work("Working out the dry run", (p, ct) => _planner.Locate(where, rules, p, ct)), pane, true);
    }

    /// <summary>Upgraded videos whose original is still waiting for a decision.</summary>
    void ShowReviews()
    {
        var waiting = _catalog.Reviews();
        if (waiting.Count == 0) return;
        var v = new ReviewView(this, waiting, (settled, remove) =>
        {
            _overlay.Finish();
            foreach (var r in settled) _catalog.EndReview(r.Id);
            if (remove.Count > 0) DeletePaths(remove); else Say($"{settled.Count} original(s) kept.");
        });
        _overlay.Present("Upgraded videos", v, null, OverlayWindow.Button("Close", _overlay.Finish), v.ApplyButton);
    }

    static IEnumerable<string> ColumnsOf(IReadOnlySet<TagField> fields) => Row.Columns.Where(c => fields.Contains(c.Field)).Select(c => c.Column);
    public List<string> HiddenColumns(IReadOnlySet<TagField> fields) => ColumnsOf(fields).Where(k => Changing.Any(p => p.Hides(k))).ToList();
    public void ShowColumns(IEnumerable<string> columns) { var keys = columns.ToList(); foreach (var p in Changing.ToList()) p.ShowColumns(keys); }
    /// <summary>The panes that show files whose tags the dry run changes.</summary>
    IEnumerable<PaneControl> Changing => new[] { LeftPane, RightPane }.Where(p => p.Rows.Any(r => Preview?.ChangesFor(r.Path) is not null));

    void NewFolder_Click(object s, RoutedEventArgs e)
    {
        var pane = _active;
        var box = new TextBox { MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
        async void Go()
        {
            var (name, parent, rules) = (box.Text.Trim(), pane.CurrentFolder!, Rules);
            _overlay.Finish();
            ShowPlan(await Work("Working out the dry run", (_, _) => _planner.NewFolder(parent, name, rules)), pane);
        }
        box.KeyDown += (_, k) => { if (k.Key == Key.Enter) Go(); };
        _overlay.Present("New folder", new StackPanel { Children = { Text($"Name of the new folder in {pane.CurrentFolder}"), box } }, null,
            OverlayWindow.Button("Cancel", _overlay.Finish), OverlayWindow.Button("Preview", Go, true));
        box.Focus();
    }

    async void Undo_Click(object s, RoutedEventArgs e)
    {
        var rules = Rules;
        if (_executor.NextToUndo() is null) { Say("There is nothing to undo."); return; }
        var plan = await Work("Working out the dry run", (_, _) => _executor.PlanNextUndo(rules)!);
        ShowPlan(plan, _active);
    }

    bool _measuringUndo, _measureUndoAgain;

    /// <summary>Shows on the Clear Undo button how much is kept for Undo. Measured in the background, since a drive may be slow to answer.</summary>
    public async void RefreshUndoSize()
    {
        if (_measuringUndo) { _measureUndoAgain = true; return; }
        _measuringUndo = true;
        do
        {
            _measureUndoAgain = false;
            try { UndoSize.Text = $"Clear Undo ({Row.FormatSize(await Task.Run(() => UndoStore.Find(_catalog).Size))})"; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { UndoSize.Text = "Clear Undo"; }
        } while (_measureUndoAgain);
        _measuringUndo = false;
    }

    async void ClearUndo_Click(object s, RoutedEventArgs e)
    {
        // Carrying on with an interrupted operation needs its undo data, so that is decided first.
        if (_executor.Interrupted().Count > 0) { OfferInterrupted(); Say("Decide about the interrupted operation first. Then the undo data can be cleared."); return; }
        var all = await Work("Measuring the undo data", (_, ct) => UndoStore.Find(_catalog, ct));
        if (all is null) return;
        Forms.ClearUndo(_overlay, all, Rules, async chosen =>
        {
            IsChanging = true;
            var r = await Work("Clearing undo data", (p, ct) => UndoStore.Clear(chosen, p, ct));
            IsChanging = false;
            LeftPane.Reload();
            RightPane.Reload();
            RefreshUndoSize();
            if (r is null) return;
            Say($"{(r.Cancelled ? "Stopped early. " : "")}{Row.FormatSize(r.Bytes)} of undo data cleared, {r.Files:N0} file(s)." + (r.Failed > 0 ? $" {r.Failed:N0} could not be removed: {r.Problem}" : ""));
        });
    }

    // ---- dry run and execution ----

    void ShowPlan(OperationPlan? plan, PaneControl from, bool onMap = false)
    {
        if (plan is null) return;
        // Other operations need to show what happens in the pane under the map.
        if (!onMap && !plan.Steps.All(x => x.Kind == StepKind.Unedit)) CloseMap();
        Draw(plan);
        PlanView? view = null;
        view = new PlanView(plan, this, () =>
        {
            Confirmation c;
            try { c = plan.Confirm(); }
            catch (InvalidOperationException e) { Say(e.Message); return; }
            _overlay.Finish();
            ClearPreview();
            _ = Execute((p, ct) => _executor.Run(c, p, ct), plan, from);
        }, () => Draw(plan));
        _overlay.Present("Dry run: " + plan.Title, view, () => { ClearPreview(); Say("Cancelled. Nothing was changed."); },
            OverlayWindow.Button("Cancel", _overlay.Dismiss), view.ConfirmButton);
    }

    void Draw(OperationPlan plan)
    {
        Preview = new PreviewModel(plan);
        LeftPane.ShowPreviewMarks();
        RightPane.ShowPreviewMarks();
        _map?.Redraw();
        Idle();
        UpdateButtons();
    }

    void ClearPreview()
    {
        Preview = null;
        LeftPane.ShowPreviewMarks();
        RightPane.ShowPreviewMarks();
        _map?.Redraw();
        Idle();
        UpdateButtons();
    }

    async Task Execute(Func<IProgress<StepProgress>, CancellationToken, OperationResult> run, OperationPlan? plan, PaneControl from)
    {
        IsChanging = true;
        PauseB.Visibility = Visibility.Visible;
        PauseB.Content = "Pause";
        var result = await Work(plan?.Title ?? "Continuing", (_, ct) =>
        {
            long last = 0;
            var p = new Direct(x =>
            {
                if (x.Done < x.Total && Environment.TickCount64 - last < 100) return;
                last = Environment.TickCount64;
                Dispatcher.BeginInvoke(() => { if (Busy && !_paused) ShowProgress($"{plan?.Verb ?? "Working"}: {Path.GetFileName(x.Current)}", x.Done, x.Total); });
            });
            return run(p, ct);
        });
        IsChanging = false;
        LeftPane.Reload();
        RightPane.Reload();
        RefreshUndoSize();
        // Only the folders this operation changed are read again, each without its subfolders.
        ListFolders(result?.Steps.Where(s => s.Status == StepStatus.Done).SelectMany(s => s.Kind is StepKind.CreateFolder or StepKind.RemoveFolder
            ? new[] { s.Source, Path.GetDirectoryName(s.Source) }
            : new[] { Path.GetDirectoryName(s.Source), s.Dest is null ? null : Path.GetDirectoryName(s.Dest) }) ?? [], 2);
        _map?.Refresh();
        if (result is null) return;

        // Files left behind are selected, ready to be looked at or deleted as a separate operation.
        var left = plan is { RemovesSource: true } ? plan.Items.Where(i => i.Outcome == Outcome.LeftBehind && !i.Excluded && i.Group is not null).Select(i => i.Source.Path).ToList() : [];
        if (left.Count > 0)
        {
            if (left.All(f => PathRules.Same(Path.GetDirectoryName(f)!, from.CurrentFolder!))) from.SelectPaths(left);
            else from.ShowList("Left behind", left, true);
            SetActive(from);
            UpdateButtons();
        }
        bool review = result.Steps.Any(x => x.Kind == StepKind.Upgrade && x.Status == StepStatus.Done);
        if (!ShowResult(result, left.Count, review) && review) ShowReviews();
    }

    sealed class Direct(Action<StepProgress> act) : IProgress<StepProgress> { public void Report(StepProgress v) => act(v); }

    bool ShowResult(OperationResult r, int left, bool review)
    {
        // Folder steps are not counted as files, but a folder that could not be made or removed is still a failure to report.
        static bool FolderStep(Step x) => x.Kind is StepKind.CreateFolder or StepKind.RemoveFolder;
        int done = r.Count(StepStatus.Done), skipped = r.Count(StepStatus.Skipped), failed = r.Steps.Count(x => x.Status == StepStatus.Failed);
        int folders = r.Steps.Count(x => x.Status == StepStatus.Done && x.Kind == StepKind.CreateFolder);
        var count = done == 0 && folders > 0 ? $"{folders} folder(s) created" : $"{done} done";
        var text = (r.Status == "cancelled" ? "Stopped early. " : "") + count + (skipped > 0 ? $", {skipped} skipped" : "") + (failed > 0 ? $", {failed} failed" : "") + (left > 0 ? $". {left} duplicate(s) were left behind and are now selected in the {Side(_active)} pane." : ".");
        Say(text);
        if (skipped + failed == 0 && r.Status == "done") return false; // nothing to decide, so no window
        var list = new ListView { Margin = new(0, 8, 0, 0) };
        var g = new GridView();
        foreach (var (h, b, w) in new[] { ("Result", "Status", 80.0), ("File", "Source", 380.0), ("Reason", "Detail", 330.0) }) g.Columns.Add(new GridViewColumn { Header = h, Width = w, DisplayMemberBinding = new System.Windows.Data.Binding(b) });
        list.View = g;
        list.ItemsSource = r.Steps.Where(s => s.Status == StepStatus.Failed || (s.Status != StepStatus.Done && !FolderStep(s))).ToList();
        var dock = new DockPanel();
        var head = Text(text);
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        if (list.Items.Count > 0) dock.Children.Add(list);
        var buttons = new List<Button>();
        if (r.Status == "cancelled")
        {
            buttons.Add(OverlayWindow.Button("Leave it as it is", () => { _executor.Abandon(r.Id); _overlay.Finish(); }));
            buttons.Add(OverlayWindow.Button("Carry on", () => { _overlay.Finish(); _ = Execute((p, ct) => _executor.Resume(r.Id, p, ct), null, _active); }));
        }
        buttons.Add(OverlayWindow.Button("Save list…", () => Forms.SaveCsv(this, r)));
        buttons.Add(review ? OverlayWindow.Button("Next: check the new videos", ShowReviews, true) : OverlayWindow.Button("Close", _overlay.Finish, true));
        _overlay.Present("Results", dock, null, [.. buttons]);
        return true;
    }

    void OfferInterrupted()
    {
        var op = _executor.Interrupted().FirstOrDefault();
        if (op is null) return;
        var steps = _catalog.Steps(op.Id);
        _overlay.Present("An operation was interrupted", Text($"\"{op.Title}\" from {op.Started:g} did not finish.\n\n{steps.Count(x => x.Status == StepStatus.Done)} of {steps.Count} steps were done. No partial files are left looking complete.\n\nYou can carry on, leave things as they are, or leave them and then use Undo."), null,
            OverlayWindow.Button("Decide later", _overlay.Finish),
            OverlayWindow.Button("Leave it as it is", () => { _executor.Abandon(op.Id); _overlay.Finish(); }),
            OverlayWindow.Button("Carry on", () => { _overlay.Finish(); _ = Execute((p, ct) => _executor.Resume(op.Id, p, ct), null, _active); }, true));
    }

    // ---- duplicates ----

    void Find_Click(object s, RoutedEventArgs e)
    {
        CloseMap();
        var pane = _active;
        var paths = pane.Selected.Count > 0 ? Paths(pane) : pane.ShowsList ? pane.Rows.Select(r => r.Path).ToList() : [pane.CurrentFolder!];
        var what = pane.Selected.Count > 0 ? $"the {paths.Count} selected item(s)" : pane.ShowsList ? "the list shown" : pane.CurrentFolder!;
        var other = Other(pane).CurrentFolder!;
        var against = Rules.CollectionOf(other) ?? other;
        _overlay.Present("Find duplicates", Text($"Look in {what}.\n\nWithin: find copies of the same photo inside it.\nCompare: find out which photos are missing from {against}. Use this for Google Takeout.\n\nThis changes nothing."), null,
            OverlayWindow.Button("Cancel", _overlay.Finish),
            OverlayWindow.Button("Find within", () => { _overlay.Finish(); FindWithin(paths, what); }),
            OverlayWindow.Button("Compare with other side", () => { _overlay.Finish(); Compare(pane, paths, against); }, true));
    }

    static List<FileRecord> Collect(IEnumerable<string> paths, CancellationToken ct) =>
        paths.SelectMany(p => Directory.Exists(p) ? Scanner.Files(p, true, null, ct) : Scanner.Describe(p) is { } r ? [r] : []).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();

    async void FindWithin(List<string> paths, string what)
    {
        var groups = await Work("Looking for duplicates", (p, ct) => new DuplicateFinder(Indexer).Find(Collect(paths, ct), true, p, ct));
        if (groups is null) return;
        ShowDuplicates($"{groups.Count} group(s) of matching photos", $"In {what}", groups, false);
    }

    void ShowDuplicates(string heading, string sub, IEnumerable<DuplicateGroup> groups, bool canIgnore)
    {
        var v = new DuplicatesView(this, heading, sub, groups, canIgnore);
        _overlay.Present("Duplicates", v, null, OverlayWindow.Button("Close", _overlay.Finish), v.DeleteButton);
    }

    sealed record Comparison(List<FileRecord> Source, Dictionary<string, MatchResult> Matches);

    async void Compare(PaneControl pane, List<string> paths, string against)
    {
        if (paths.Any(p => PathRules.IsUnder(against, p) || PathRules.IsUnder(p, against))) { Say("Those folders overlap. Use \"Find within\" instead."); return; }
        var c = await Work("Comparing", (p, ct) =>
        {
            var source = Collect(paths, ct).Where(f => f.IsMedia).ToList();
            return new Comparison(source, new Matcher(Indexer).Match(source, Scanner.Files(against, true, null, ct).ToList(), true, p, ct));
        });
        if (c is null) return;
        MatchResult? M(FileRecord f) => c.Matches.GetValueOrDefault(f.Path);
        var online = c.Source.Where(f => f.OnlineOnly).ToList();
        (string Text, List<FileRecord> Files)[] groups =
        [
            ($"Only here: missing from {against}", c.Source.Where(f => M(f) is null && !f.OnlineOnly).ToList()),
            ("Better here: the other side has a lower-quality copy", c.Source.Where(f => M(f) is { Level: > MatchLevel.Possible, Quality: MatchQuality.SourceIsBetter }).ToList()),
            ("Possible matches: could not be confirmed, so check these", c.Source.Where(f => M(f)?.Level == MatchLevel.Possible).ToList()),
            ("Better there: the other side has a better copy", c.Source.Where(f => M(f) is { Level: > MatchLevel.Possible, Quality: MatchQuality.ExistingIsBetter }).ToList()),
            ("Already there", c.Source.Where(f => M(f) is { Level: > MatchLevel.Possible, Quality: MatchQuality.Same }).ToList()),
            ("Online only: not checked", online)
        ];
        var panel = new StackPanel { Children = { Text($"{c.Source.Count} photos and videos compared with {against}") } };
        foreach (var (text, files) in groups.Where(g => g.Files.Count > 0))
        {
            var b = OverlayWindow.Button("Show and select", () =>
            {
                pane.ShowList(text.Split(':')[0], files.Select(f => f.Path), true);
                foreach (var r in pane.Rows)
                    if (c.Matches.TryGetValue(r.Path, out var m)) { r.MatchPath = m.Existing.Path; r.BadgeLevel = m.Level; r.BadgeChecked = true; r.Badge = $"{PreviewModel.LevelText(m.Level)}: {m.Existing.Path}"; }
                SetActive(pane);
                UpdateButtons();
                Say($"{files.Count} file(s) listed and selected. Choose Copy, Move or another operation, or press Back to return to the folder.");
            });
            var row = new DockPanel { Margin = new(0, 8, 0, 0) };
            DockPanel.SetDock(b, Dock.Right);
            row.Children.Add(b);
            row.Children.Add(new TextBlock { Text = $"{files.Count}", FontSize = 20, FontWeight = FontWeights.SemiBold, Width = 80, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(row);
        }
        _overlay.Present("Comparison", new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, null, OverlayWindow.Button("Close", _overlay.Finish, true));
    }

    /// <summary>Opens one copy in each pane, so any operation can be used to sort it out.</summary>
    public void JumpTo(List<string> paths)
    {
        CloseMap();
        Open(LeftPane, paths[0]);
        if (paths.Count > 1) Open(RightPane, paths[1]);
        static void Open(PaneControl p, string file) { p.Go(Path.GetDirectoryName(file)!); p.SelectPaths([file]); p.ShowPhoto(file); }
    }

    public void ShowPair(string source, string? existing)
    {
        _active.ShowPhoto(source);
        if (existing is not null) Other(_active).ShowPhoto(existing, "Existing copy");
    }

    public async Task<bool> Ignore(List<DuplicateGroup> groups)
    {
        var ok = await Work("Saving", (_, ct) => { foreach (var g in groups) { ct.ThrowIfCancellationRequested(); _alerts.Ignore(g); } return "ok"; });
        if (ok is not null) { _duplicatesStale = true; ScheduleBackground(1); }
        return ok is not null;
    }

    /// <summary>Advanced: looks for copies of the same photo anywhere in one collection. Never runs by itself.</summary>
    void CheckCollection(string collection) => Forms.CheckCollection(_overlay, collection, _state, _store, (depth, order) => CheckCollection(collection, depth, order));

    async void CheckCollection(string collection, CheckDepth depth, DuplicateOrder order)
    {
        CloseMap();
        var report = await Work($"Checking {collection} for duplicates", (p, ct) =>
        {
            var r = _alerts.Check(collection, depth, p, ct);
            var groups = DuplicateFinder.Order(r.Alerts.Select(a => a.Group), order);
            return r with { Alerts = groups.Select(g => new DuplicateAlerts.Alert(collection, g)).ToList() };
        });
        if (report is null) return;
        var notes = string.Join(" ", new[] { report.OnlineOnly > 0 ? $"{report.OnlineOnly} online-only file(s) were not checked." : null, report.Problems.Count > 0 ? report.Problems[0].Message : null }.OfType<string>());
        ShowDuplicates($"{report.Alerts.Count} group(s) of matching photos in {collection}", ("Nothing happens to them unless you decide. Ignored ones stay ignored until another copy turns up. " + notes).Trim(), report.Alerts.Select(a => a.Group), true);
    }

    // ---- list of the files in collections ----

    // The files in collections are listed, without being opened, at startup, when a folder is marked, and on Ctrl+R.
    // The badges use that list to show which photos elsewhere are already in a collection. Opening a folder, or changing
    // one with an operation, lists that folder again without its subfolders. After each listing that changed something,
    // the collections are checked for identical files and the same picture with other tags, mostly from what the catalog
    // already knows. Visual matches are only looked for when the user asks, from the Advanced menu.
    readonly DispatcherTimer _background = new();
    CancellationTokenSource? _check;
    List<FileRecord>? _collectionFiles;
    bool _listNeeded = true, _checking, _runAgain;
    int _listed;
    Dictionary<string, List<DuplicateGroup>>? _duplicates;
    bool _duplicatesStale = true;
    readonly HashSet<string> _staleFolders = new(StringComparer.OrdinalIgnoreCase);
    bool ListPending => _listNeeded || _staleFolders.Count > 0;

    void ListCollections() { _listNeeded = true; ScheduleBackground(1, restart: true); }
    void Rebadge() { foreach (var r in LeftPane.Rows.Concat(RightPane.Rows)) r.BadgeChecked = false; ScheduleBackground(1); }
    void ListFolders(IEnumerable<string?> folders, double seconds = 1)
    {
        foreach (var f in folders) if (f is not null && Rules.CollectionOf(f) is not null) _staleFolders.Add(f.TrimEnd('\\'));
        ScheduleBackground(seconds);
    }

    /// <summary>A running listing is left to finish, and what came up meanwhile runs afterwards. Only <paramref name="restart"/> stops it.</summary>
    void ScheduleBackground(double seconds, bool restart = false)
    {
        if (_checking && restart) _check?.Cancel();
        else if (_checking) { _runAgain = true; return; } // it is scheduled again when it ends
        _background.Stop();
        _background.Interval = TimeSpan.FromSeconds(seconds);
        _background.Start();
    }

    void PauseBackground() { _background.Stop(); _check?.Cancel(); }

    async Task RunBackground()
    {
        if (Busy) return; // rescheduled when the work ends
        if (_checking) { _runAgain = true; return; }
        _checking = true;
        _check = new();
        var ct = _check.Token;
        bool again = false;
        _runAgain = false;
        bool full = _listNeeded || _collectionFiles is null;
        var folders = _staleFolders.ToList();
        try
        {
            if (full || folders.Count > 0)
            {
                _listNeeded = false;
                _staleFolders.Clear();
                var (rules, known) = (Rules, _collectionFiles);
                var progress = new Progress<int>(n => { if (_checking && !ct.IsCancellationRequested) AlertB.Content = $"Listing collections: {n:N0} files"; });
                var files = await Task.Run(() => full ? ListAll(rules, progress, ct) : Relist(rules, known!, folders, ct));
                if (files is not null)
                {
                    _collectionFiles = files;
                    _duplicatesStale = true;
                    foreach (var r in LeftPane.Rows.Concat(RightPane.Rows)) r.BadgeChecked = false;
                }
            }
            foreach (var pane in new[] { LeftPane, RightPane }) await Badge(pane, ct);
            if (_duplicatesStale && _collectionFiles is { } listed)
            {
                var (rules, alerts) = (Rules, _alerts);
                var shown = new Progress<Core.Progress>(x => { if (_checking && !ct.IsCancellationRequested) AlertB.Content = x.Total > 0 ? $"Checking collections for duplicates: {x.Text.ToLowerInvariant()}, {x.Done:N0} of {x.Total:N0}" : "Checking collections for duplicates…"; });
                _duplicates = await Task.Run(() => rules.Collections.ToDictionary(c => c, c =>
                    alerts.Find(c, listed.Where(f => PathRules.IsUnder(f.Path, c)).ToList(), CheckDepth.SamePicture, shown, ct).Select(a => a.Group).ToList(), StringComparer.OrdinalIgnoreCase));
                _duplicatesStale = false;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or AggregateException)
        {
            // Interrupted, for example by an operation: what it was doing is done again later.
            again = true;
            _duplicatesStale = true;
            _listNeeded |= full;
            foreach (var f in folders) _staleFolders.Add(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Say("Listing the collections stopped: " + e.Message); }
        finally
        {
            _checking = false;
            ShowCollections();
            if ((again || _runAgain || ListPending) && !Busy) ScheduleBackground(again ? 2 : 1);
        }
    }

    static List<FileRecord> ListAll(FolderRules rules, IProgress<int> progress, CancellationToken ct)
    {
        var all = new List<FileRecord>();
        foreach (var c in rules.Collections)
            if (Directory.Exists(c))
                foreach (var f in Scanner.Files(c, true, null, ct)) { all.Add(f); if (all.Count % 500 == 0) progress.Report(all.Count); }
        return all;
    }

    /// <summary>Lists again only the files directly in the given folders, and keeps the rest of the list. Null when nothing changed.</summary>
    static List<FileRecord>? Relist(FolderRules rules, List<FileRecord> known, List<string> folders, CancellationToken ct)
    {
        static string Dir(string path) => Path.GetDirectoryName(path)!.TrimEnd('\\');
        var wanted = folders.Where(f => rules.CollectionOf(f) is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return null;
        var byPath = known.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var all = known.Where(f => !wanted.Contains(Dir(f.Path))).ToList();
        bool changed = false;
        foreach (var d in wanted)
        {
            ct.ThrowIfCancellationRequested();
            int before = known.Count(f => Dir(f.Path).Equals(d, StringComparison.OrdinalIgnoreCase));
            var now = Directory.Exists(d) ? Scanner.Files(d, false, null, ct).ToList() : [];
            foreach (var f in now)
            {
                // An unchanged file keeps everything already worked out about it.
                if (byPath.TryGetValue(f.Path, out var old) && old.Size == f.Size && old.ModifiedUtc == f.ModifiedUtc) all.Add(old);
                else { all.Add(f); changed = true; }
            }
            if (now.Count != before) changed = true;
        }
        return changed ? all : null;
    }

    /// <summary>Badges photos outside collections that are already in one: identical, or the same picture with other tags.</summary>
    async Task Badge(PaneControl pane, CancellationToken ct)
    {
        if (_collectionFiles is null || pane.CurrentFolder is null) return;
        if (!pane.ShowsList && Rules.CollectionOf(pane.CurrentFolder) is not null) return;
        var rows = pane.Rows.Where(r => r is { IsFolder: false, IsGhost: false, BadgeChecked: false, Record.IsMedia: true, Record.OnlineOnly: false }).ToList();
        if (rows.Count == 0 || _collectionFiles.Count == 0) return;
        var existing = _collectionFiles;
        if (rows.Count > 50) AlertB.Content = $"Comparing {rows.Count} files with your collections…";
        var m = await Task.Run(() => new Matcher(Indexer).Known(rows.Select(r => r.Record!).ToList(), existing, ct));
        foreach (var r in rows)
        {
            var hit = m.GetValueOrDefault(r.Path);
            r.BadgeChecked = true;
            r.BadgeLevel = hit?.Level ?? MatchLevel.None;
            r.MatchPath = hit?.Existing.Path;
            r.Badge = hit is null ? null : "✓ In collection";
        }
    }

    void ShowCollections()
    {
        int count = Rules.Collections.Count;
        _listed = _collectionFiles?.Count ?? 0;
        int groups = _duplicates?.Values.Sum(g => g.Count) ?? 0;
        AlertB.Content = count == 0 ? "No collection marked yet"
            : _collectionFiles is null || ListPending ? "Listing collections…"
            : $"{count} collection{(count == 1 ? "" : "s")}, {_listed:N0} files" + (_duplicates is null || _duplicatesStale ? "" : groups == 0 ? ", no duplicates" : $", ⚠ {groups:N0} group{(groups == 1 ? "" : "s")} of duplicates");
        AlertB.Background = groups > 0 && !_duplicatesStale ? System.Windows.Media.Brushes.LightYellow : System.Windows.Media.Brushes.White;
    }

    void Collections_Click(object s, RoutedEventArgs e)
    {
        if (Preview is not null || Busy) return;
        if (Rules.Collections.Count == 0) { Say("Open your photo library in a pane and use \"Mark folder\" to make it a Collection."); return; }
        var files = _collectionFiles ?? [];
        var panel = new StackPanel { Children = { Text("Folders marked as Collections. Each is checked for identical files and the same picture with other tags whenever it is listed. To also find resized and recompressed copies, open it in a pane and choose Advanced, then \"Check this collection for duplicates\".") } };
        foreach (var c in Rules.Collections)
        {
            int n = files.Count(f => PathRules.IsUnder(f.Path, c));
            var found = _duplicatesStale ? null : _duplicates?.GetValueOrDefault(c);
            var open = OverlayWindow.Button("Open", () => { _overlay.Finish(); _active.Go(c); });
            var row = new DockPanel { Margin = new(0, 8, 0, 0) };
            DockPanel.SetDock(open, Dock.Right);
            row.Children.Add(open);
            if (found is { Count: > 0 })
            {
                var show = OverlayWindow.Button($"Duplicates ({found.Count:N0})", () => { _overlay.Finish(); ShowDuplicates($"{found.Count} group(s) of matching photos in {c}", "Identical files and the same picture with other tags. Nothing happens to them unless you decide. Ignored ones stay ignored until another copy turns up.", DuplicateFinder.Order(found, _state.DuplicateOrder), true); });
                DockPanel.SetDock(show, Dock.Right);
                show.Margin = new(0, 0, 8, 0);
                row.Children.Add(show);
            }
            row.Children.Add(new TextBlock { Text = _collectionFiles is null ? "…" : $"{n:N0}", FontSize = 20, FontWeight = FontWeights.SemiBold, Width = 110, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = c, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(row);
        }
        _overlay.Present("Collections", new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, null, OverlayWindow.Button("Close", _overlay.Finish, true));
    }

    public void ToggleMark(string folder, FolderMark mark, bool on)
    {
        try { _catalog.SetMark(folder, mark, on); } catch (InvalidOperationException e) { MessageBox.Show(this, e.Message, "Family Photo Consolidator"); return; }
        Rules = _catalog.Rules();
        foreach (var r in LeftPane.Rows.Concat(RightPane.Rows)) { r.BadgeChecked = false; r.Badge = null; }
        LeftPane.Reload();
        RightPane.Reload();
        ListCollections();
    }

    // ---- other buttons ----

    void Swap_Click(object s, RoutedEventArgs e)
    {
        CloseMap();
        var (a, b) = (LeftPane.CurrentFolder!, RightPane.CurrentFolder!);
        LeftPane.Go(b);
        RightPane.Go(a);
    }

    void Advanced_Click(object s, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = (UIElement)s, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        // Each item shows its name and, below it, a one-line description.
        void Item(string text, Action? act, string tip)
        {
            var header = new StackPanel { Margin = new(0, 2, 0, 2) };
            header.Children.Add(new TextBlock { Text = text });
            header.Children.Add(new TextBlock { Text = tip, FontSize = FontSize * 0.88, Opacity = 0.7, MaxWidth = 460, TextWrapping = TextWrapping.Wrap });
            var i = new MenuItem { Header = header, IsEnabled = act is not null && !Busy && Preview is null };
            System.Windows.Automation.AutomationProperties.SetName(i, text);
            if (act is not null) i.Click += (_, _) => act();
            m.Items.Add(i);
        }
        var shown = new[] { LeftPane.ShownPhoto, RightPane.ShownPhoto }.OfType<string>().Where(f => FileTypes.KindOf(f) is MediaKind.Photo or MediaKind.Raw or MediaKind.Video).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Item("Compare the two photos shown\u2026", shown.Count == 2 ? () => Compare(shown) : null, "Shows the photos in both preview areas side by side, to zoom, flicker between them or highlight what differs");
        var collection = _active.ShowsList || _active.CurrentFolder is null ? null : Rules.CollectionOf(_active.CurrentFolder);
        Item("Check this collection for duplicates\u2026", collection is not null ? () => CheckCollection(collection) : null, collection is not null ? $"Looks for copies of the same photo anywhere in {collection}. Reads every file, so the first time can take hours" : "Open a folder of a Collection in this pane first. Looks for copies of the same photo anywhere in it");
        Item("Ignored duplicates…", () => Forms.Ignored(_overlay, _catalog, () => { }), "Lists the duplicates you chose to ignore, so you can stop ignoring them");
        Item("Empty holding folder…", () => Forms.EmptyHolding(_overlay, this, _active.CurrentFolder!), "Permanently removes files deleted on this drive when it has no Recycle Bin. Cannot be undone");
        m.Items.Add(new Separator());
        int waiting = _catalog.Reviews().Count;
        Item($"Videos waiting for review ({waiting})\u2026", waiting > 0 ? ShowReviews : null, "New video copies whose original you have not decided about yet");
        bool some = _active.Selected.Count > 0;
        Item("Flatten…", some ? Flatten : null, "Brings the files from nested subfolders into one folder, in place or into the other pane");
        Item("Upgrade container…", some ? Upgrade : null, "Puts the selected AVI, MTS, MKV, WMV or MPG videos, or the films of a DVD, into MP4 or MOV, without re-encoding");
        Item("Import Takeout details…", some ? Takeout : null, "Copies dates, places and descriptions from the selected Google Takeout photos into the matching photos in the other pane");
        m.IsOpen = true;
    }

    void Settings_Click(object s, RoutedEventArgs e) => Forms.Settings(_overlay, this, _state, _store, _catalog, size => { FontSize = size; }, () => { Indexer.Strictness = _state.Strictness; foreach (var r in LeftPane.Rows.Concat(RightPane.Rows)) r.BadgeChecked = false; Rebadge(); });

    public static TextBlock Text(string t) => new() { Text = t, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (IsChanging)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Files are still being changed. Use Cancel in the status bar first; you can carry on next time.", "Family Photo Consolidator");
            return;
        }
        PauseBackground();
        _work?.Cancel();
        CloseMap();
        LeftPane.SaveState();
        RightPane.SaveState();
        _overlay.Exit();
        var r = RestoreBounds;
        (_state.Maximized, _state.Left, _state.Top, _state.Width, _state.Height) = (WindowState == WindowState.Maximized, r.Left, r.Top, r.Width, r.Height);
        _store.Save(_state);
    }
}
