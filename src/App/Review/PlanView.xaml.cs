using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>The overlay content for a dry run: what will happen, what needs deciding, and the files involved.</summary>
public partial class PlanView : UserControl
{
    readonly OperationPlan _plan;
    readonly MainWindow _main;
    readonly Action _changed;
    readonly List<ItemVm> _items;
    bool _filling, _jump;

    public Button ConfirmButton { get; }

    public PlanView(OperationPlan plan, MainWindow main, Action confirm, Action changed)
    {
        InitializeComponent();
        (_plan, _main, _changed) = (plan, main, changed);
        _items = plan.Items.Select(i => new ItemVm(i, plan, main.Thumbs, Recalculate)).ToList();
        ConfirmButton = OverlayWindow.Button("", confirm, true);
        Heading.Text = plan.Title;
        Fill();
        ShowBox.SelectedIndex = 0;
        foreach (var t in new[] { "All files", "Only affected files", "Only files needing attention" }) PanesBox.Items.Add(t);
        PanesBox.SelectedIndex = (int)main.PreviewRows;
    }

    void Panes_Changed(object sender, SelectionChangedEventArgs e) => _main.PreviewRows = (PreviewRows)PanesBox.SelectedIndex;
    void Compare_Click(object sender, RoutedEventArgs e) { if (((FrameworkElement)sender).DataContext is ItemVm { ExistingPath: { } other } i) _main.Compare([i.Item.Source.Path, other]); }

    string Verb => _plan.Verb.ToLowerInvariant();

    bool _pending;
    void Recalculate()
    {
        if (_pending) return;
        _pending = true;
        Dispatcher.BeginInvoke(() => { _pending = false; _plan.Recalculate(); Fill(); ListFiles(); _changed(); }, DispatcherPriority.Background);
    }

    void Fill()
    {
        _filling = true;
        int n = _plan.FilesChanged, folders = _plan.Steps.Count(s => s.Kind == StepKind.CreateFolder);
        var parts = new List<string>();
        int tagged = _plan.CopiesTagged;
        if (n > 0 || folders + tagged == 0) parts.Add($"{n} file(s) to {Verb}");
        if (tagged > 0) parts.Add($"{tagged} existing cop{(tagged == 1 ? "y gets" : "ies get")} missing tags");
        if (folders > 0) parts.Add($"{folders} folder(s) to create");
        void Add(Outcome o, string t) { if (_plan.Count(o) is > 0 and var c) parts.Add($"{c} {t}"); }
        Add(Outcome.LeftBehind, "left behind"); Add(Outcome.NoChange, "already in place"); Add(Outcome.Blocked, "cannot be included"); Add(Outcome.Undecided, "waiting for your choice");
        int over = _plan.Items.Count(i => i.Overwrites && i.Outcome == Outcome.Proceed);
        if (over > 0) parts.Add($"{over} OVERWRITTEN");
        if (_plan.BytesToWrite > 0) parts.Add($"{Row.FormatSize(_plan.BytesToWrite)} to write" + (_plan.FreeBytes is { } f ? $" ({Row.FormatSize(f)} free now, {Row.FormatSize(Math.Max(0, f - _plan.BytesToWrite))} after)" : ""));
        Counts.Text = "Nothing has changed yet.  " + string.Join("  ·  ", parts);

        Questions.Children.Clear();
        foreach (var g in _plan.Matches)
        {
            var key = g.Key;
            int gifts = g.Count(i => i.Gift?.Payload is not null);
            var more = gifts == 0 ? "" : $" {gifts} of them know{(gifts == 1 ? "s" : "")} a date, place or other tag that the existing copy lacks; choose Custom to add {(gifts == 1 ? "it" : "those")}.";
            Ask($"{g.Count()} of these {_plan.Items.Count(i => !i.IsSidecar)} files: {PreviewModel.GroupText(key)}.{more}", _plan.Choices.GetValueOrDefault(key),
                [(GroupChoice.Proceed, $"{_plan.Verb} them anyway"), (GroupChoice.LeaveBehind, "Leave them behind"), (GroupChoice.Custom, "Custom: decide one by one")],
                c => { _plan.Choices[key] = c; _jump = c == GroupChoice.Custom; Recalculate(); });
        }
        int clash = _plan.Items.Count(i => i.HasNameConflict);
        if (clash > 0)
            Ask($"{clash} file(s) have the same name as a different file in the target.", _plan.NameChoice,
                [(NameChoice.KeepBoth, "Keep both, adding a number"), (NameChoice.LeaveBehind, "Leave them behind"), (NameChoice.Overwrite, "Overwrite the existing file"), (NameChoice.Custom, "Custom: decide one by one")],
                c => { _plan.NameChoice = c; _jump = c == NameChoice.Custom; Recalculate(); });
        if (_plan.Kind == OperationKind.Edit)
        {
            var hidden = _main.HiddenColumns(_plan.Items.Where(i => i.Outcome == Outcome.Proceed).SelectMany(i => i.Edit!.Changes).Select(c => c.Field).ToHashSet());
            if (hidden.Count > 0)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                line.Children.Add(Note($"Some changes are in columns that are hidden in the pane: {string.Join(", ", hidden)}.", false));
                line.Children.Add(OverlayWindow.Button("Show them", () => { _main.ShowColumns(hidden); Recalculate(); }));
                Questions.Children.Add(line);
            }
        }
        foreach (var w in _plan.Warnings) Questions.Children.Add(Note(w, true));
        if (_plan.CollectionChanges.Count > 0)
        {
            var text = "SECOND WARNING: " + string.Join(" ", _plan.CollectionChanges.GroupBy(c => c.Collection).Select(g =>
                $"this will {string.Join(", ", g.Select(c => $"{c.Action} {c.Files} file(s)"))} already in your collection {g.Key}."));
            var box = new CheckBox { Content = new TextBlock { Text = "I understand. Allow this for this operation only.", TextWrapping = TextWrapping.Wrap }, IsChecked = _plan.CollectionWarningWaived, Margin = new(0, 6, 0, 0) };
            RoutedEventHandler waive = (_, _) => { _plan.CollectionWarningWaived = box.IsChecked == true; Recalculate(); };
            box.Checked += waive;
            box.Unchecked += waive;
            Questions.Children.Add(Framed(new StackPanel { Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold }, box } }, "Danger"));
        }

        var addTags = $"dd tags to {tagged} existing cop{(tagged == 1 ? "y" : "ies")}";
        ConfirmButton.Content = n > 0 ? $"{_plan.Verb} {n} file{(n == 1 ? "" : "s")}" + (tagged > 0 ? ", a" + addTags : "") : tagged > 0 ? "A" + addTags : _plan.Verb;
        ConfirmButton.IsEnabled = _plan.CanConfirm;
        BlockerText.Text = _plan.Blocker ?? "";

        var want = new List<string> { All };
        if (_items.Any(i => i.NeedsRow)) want.Insert(0, Decide);
        if (_plan.Count(Outcome.LeftBehind) > 0) want.Add(Left);
        var was = ShowBox.SelectedItem as string;
        if (!want.SequenceEqual(ShowBox.Items.Cast<string>()))
        {
            ShowBox.Items.Clear();
            foreach (var w in want) ShowBox.Items.Add(w);
            ShowBox.SelectedItem = was is not null && want.Contains(was) ? was : want[0];
        }
        if (_jump && want.Contains(Decide)) ShowBox.SelectedItem = Decide;
        _jump = _filling = false;
    }

    const string All = "All files", Decide = "Files that need a decision", Left = "Files left behind";

    void Ask<T>(string question, T current, (T Value, string Text)[] options, Action<T> set) where T : struct, Enum
    {
        var p = new StackPanel { Children = { new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold } } };
        var row = new WrapPanel { Margin = new(0, 5, 0, 0) };
        var group = Guid.NewGuid().ToString();
        foreach (var (v, t) in options)
        {
            var r = new RadioButton { Content = t, GroupName = group, IsChecked = EqualityComparer<T>.Default.Equals(v, current), Margin = new(0, 2, 18, 2) };
            r.Checked += (_, _) => { if (!_filling) set(v); };
            row.Children.Add(r);
        }
        p.Children.Add(row);
        Questions.Children.Add(Framed(p, "Accent"));
    }

    static Border Framed(UIElement child, string brush)
    {
        var b = new Border { Child = child, BorderThickness = new(1), CornerRadius = new(4), Padding = new(10, 8, 10, 8), Margin = new(0, 0, 0, 6) };
        b.SetResourceReference(Border.BorderBrushProperty, brush);
        return b;
    }

    static TextBlock Note(string text, bool warn)
    {
        var t = new TextBlock { Text = (warn ? "⚠ " : "") + text, TextWrapping = TextWrapping.Wrap, Margin = new(2, 0, 0, 6) };
        t.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Warn" : "Quiet");
        return t;
    }

    // ---- the list ----

    void Show_Changed(object sender, SelectionChangedEventArgs e) { if (!_filling || Files.ItemsSource is null) ListFiles(); }

    string? _shown;
    sealed record StepRow(string Name, string What, string To, string From);

    void ListSteps()
    {
        if (Files.ItemsSource is not null) return;
        var g = new GridView();
        foreach (var (h, w, b) in new[] { ("File", 210.0, "Name"), ("What happens", 170.0, "What"), ("Goes to", 330.0, "To"), ("From", 330.0, "From") })
            g.Columns.Add(new GridViewColumn { Header = h, Width = w, DisplayMemberBinding = new Binding(b) });
        Files.View = g;
        Files.ItemsSource = _plan.Steps.Select(s => new StepRow(Path.GetFileName(s.Dest ?? s.Source), s.Kind switch
        {
            StepKind.Move => "Moved back", StepKind.Restore => "Restored from " + (s.Source.Contains(PathRules.HoldingFolderName) ? "the holding folder" : "the Recycle Bin"),
            StepKind.Unedit => "Previous tags put back", StepKind.Delete => "Copy removed", StepKind.RemoveFolder => "Folder removed if empty", StepKind.CreateFolder => "Folder created again", _ => s.Kind.ToString()
        }, s.Dest is null ? "" : Row.Shorten(Path.GetDirectoryName(s.Dest)!), Row.Shorten(Path.GetDirectoryName(s.Source) ?? s.Source))).ToList();
    }

    void ListFiles()
    {
        if (_plan.FixedSteps is not null) { ListSteps(); return; }
        var mode = ShowBox.SelectedItem as string ?? All;
        bool decide = mode == Decide;
        if (mode != _shown)
        {
            _shown = mode;
            Files.ItemTemplate = decide ? (DataTemplate)Resources["Decision"] : null;
            Files.View = decide ? null : FileColumns();
            Bulk.Children.Clear();
            if (decide)
            {
                Bulk.Children.Add(new TextBlock { Text = "Selected rows:", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) });
                var choices = new List<string> { ItemVm.Go(_plan), ItemVm.LeaveText };
                if (_items.Any(i => i.CanGiveTags)) choices.Add(ItemVm.TagsText);
                foreach (var o in choices)
                    Bulk.Children.Add(OverlayWindow.Button(o == ItemVm.TagsText ? "Add missing tags" : o, () => { foreach (ItemVm i in Files.SelectedItems) if (i.Options.Contains(o)) i.Choice = o; }));
                Bulk.Children.Add(OverlayWindow.Button("Select all", Files.SelectAll));
            }
        }
        var list = mode switch { Decide => _items.Where(i => i.NeedsRow), Left => _items.Where(i => i.Item.Outcome == Outcome.LeftBehind), _ => _items.AsEnumerable() };
        var next = list.ToList();
        if (Files.ItemsSource is List<ItemVm> now && now.SequenceEqual(next)) { foreach (var i in now) i.Refresh(); return; }
        Files.ItemsSource = next;
    }

    GridView FileColumns()
    {
        var g = new GridView();
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding("Included"));
        check.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "Include this file");
        if (_plan.FixedSteps is null) g.Columns.Add(new GridViewColumn { Header = "", Width = 34, CellTemplate = new DataTemplate { VisualTree = check } });
        g.Columns.Add(new GridViewColumn { Header = "File", Width = 210, DisplayMemberBinding = new Binding("Incoming.Name") });
        if (_plan.Kind == OperationKind.Edit)
        {
            var what = new FrameworkElementFactory(typeof(TextBlock));
            what.SetBinding(TextBlock.TextProperty, new Binding("OutcomeText") { Mode = BindingMode.OneWay });
            what.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            g.Columns.Add(new GridViewColumn { Header = "What happens", Width = 430, CellTemplate = new DataTemplate { VisualTree = what } });
        }
        else g.Columns.Add(new GridViewColumn { Header = "What happens", Width = 250, DisplayMemberBinding = new Binding("OutcomeText") });
        g.Columns.Add(new GridViewColumn { Header = "Goes to", Width = 330, DisplayMemberBinding = new Binding("GoesTo") });
        g.Columns.Add(new GridViewColumn { Header = "From", Width = 260, DisplayMemberBinding = new Binding("Incoming.ShortFolder") });
        return g;
    }

    void Files_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[^1] is ItemVm i) _main.ShowPair(i.Item.Source.Path, i.ExistingPath);
    }

    public sealed class ItemVm(PlanItem item, OperationPlan plan, ThumbnailLoader thumbs, Action changed) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new(null));

        public const string LeaveText = "Leave behind", ReplaceText = "Replace the existing copy", OverwriteText = "Overwrite the existing file", TagsText = "Add missing tags to the existing copy", Unset = "Choose…";
        public static string Go(OperationPlan p) => p.Verb + " anyway";

        public PlanItem Item => item;
        public Row Incoming { get; } = new(item.Source.Path, false, item.Source, thumbs);
        Row? _existing;
        string? _existingFor;

        bool ByName => item.HasNameConflict && plan.NameChoice == NameChoice.Custom;
        bool ByMatch => item.Group is { } g && plan.Choices.GetValueOrDefault(g) == GroupChoice.Custom && !item.Excluded;
        public bool NeedsRow => ByMatch || ByName;
        public override string ToString() => Path.GetFileName(item.Source.Path); // what a screen reader says
        public bool CanGiveTags => ByMatch && item.Gift?.Payload is not null;
        public string? ExistingPath => ByName && !ByMatch ? item.Wanted : item.Match?.Existing.Path;
        public Row? Existing
        {
            get
            {
                if (_existingFor != ExistingPath)
                {
                    _existingFor = ExistingPath;
                    _existing = ExistingPath is null ? null : new(ExistingPath, false, item.Match?.Existing.Path == ExistingPath ? item.Match!.Existing : Scanner.Describe(ExistingPath), thumbs);
                }
                return _existing;
            }
        }
        static string Facts(Row? r) => r is null ? "" : string.Join("  ·  ", new[] { r.Damage is null ? "" : "DAMAGED", r.SizeText, r.DimensionsText, r.TakenText }.Where(s => s.Length > 0));
        public string IncomingFacts => Facts(Incoming);
        public string ExistingFacts => Facts(Existing);
        public string Why => ByMatch ? $"{PreviewModel.LevelText(item.Match!.Level)}{item.Match.Quality switch { MatchQuality.SourceIsBetter => ", incoming is better", MatchQuality.ExistingIsBetter => ", existing is better", _ => "" }}. {item.Match.Evidence}{(CanGiveTags ? ". Could add: " + string.Join(", ", item.Gift!.Changes.Select(c => Row.Label(c.Field))) : "")}" : "A different file has this name";

        public string[] Options => ByMatch
            ? item.Group == MatchGroup.Exact ? [Unset, Go(plan), LeaveText] : CanGiveTags ? [Unset, Go(plan), LeaveText, TagsText, ReplaceText] : [Unset, Go(plan), LeaveText, ReplaceText]
            : [Unset, Go(plan), LeaveText, OverwriteText];

        public string? Choice
        {
            get => (ByMatch ? item.Choice : item.NameItemChoice) switch
            {
                ItemChoice.Proceed => Go(plan), ItemChoice.LeaveBehind => LeaveText, ItemChoice.AddTags => TagsText, ItemChoice.Replace => ByMatch ? ReplaceText : OverwriteText, _ => Unset
            };
            set
            {
                if (value is null || value == Choice) return; // null while the list is being rebuilt
                var c = value == Go(plan) ? ItemChoice.Proceed : value == LeaveText ? ItemChoice.LeaveBehind : value == TagsText ? ItemChoice.AddTags : value is ReplaceText or OverwriteText ? ItemChoice.Replace : ItemChoice.Unset;
                if (ByMatch) item.Choice = c; else item.NameItemChoice = c;
                Refresh();
                changed();
            }
        }

        public bool Included { get => !item.Excluded; set { item.Excluded = !value; changed(); } }

        public string GoesTo => item.Edit is { Payload: not null } e && item.Outcome == Outcome.Proceed ? e.Step == StepKind.Upgrade ? "New file " + Path.GetFileName(e.Target) : PathRules.Same(e.Target, item.Source.Path) ? "Into the file" : "Sidecar " + Path.GetFileName(e.Target)
            : item.Final is { } f ? Path.Combine(Row.Shorten(Path.GetDirectoryName(f)!), Path.GetFileName(f)) : "";

        static string One(FieldChange c) => $"{Row.Label(c.Field)}: {(c.New is null ? "removed" : Row.Show(c.Field, c.New))}{(c.Old is null ? "" : $" (was {Row.Show(c.Field, c.Old)})")}";

        public string OutcomeText => item.Outcome switch
        {
            Outcome.Proceed when item.Edit is { } e => (e.Step == StepKind.Upgrade ? "New copy as " + Path.GetExtension(e.Target)[1..].ToUpperInvariant() + ", original kept. " : "") + string.Join("\n", e.Changes.Select(One).Concat(e.Raw.Select(r => $"{r.Tag}: {r.New ?? "removed"}{(r.Old is null ? "" : $" (was {r.Old})")}"))),
            Outcome.LeftBehind when item.GivesTags => "Left behind. The existing copy gets: " + string.Join("; ", item.Gift!.Changes.Select(One)),
            Outcome.Proceed => item.Overwrites ? $"{plan.Verb}, replacing the existing file" : item.HasNameConflict ? $"{plan.Verb}, number added to the name" : plan.Verb,
            Outcome.LeftBehind => "Left behind: " + item.Reason, Outcome.Blocked => "Cannot: " + item.Reason, Outcome.NoChange => item.Reason ?? "No change", _ => "Needs your choice"
        };
    }
}
