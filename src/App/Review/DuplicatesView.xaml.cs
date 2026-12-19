using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>Scrollable list of duplicate groups with a keep or delete choice on every file.</summary>
public partial class DuplicatesView : UserControl
{
    readonly MainWindow _main;
    readonly bool _canIgnore;
    List<GroupVm> _all;

    public Button DeleteButton { get; }

    public DuplicatesView(MainWindow main, string heading, string sub, IEnumerable<DuplicateGroup> groups, bool canIgnore)
    {
        InitializeComponent();
        (_main, _canIgnore) = (main, canIgnore);
        _all = groups.Select(g => new GroupVm(g, main.Thumbs, canIgnore, Update)).ToList();
        (Heading.Text, Sub.Text) = (heading, sub);
        IgnoreAll.Visibility = canIgnore ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton = OverlayWindow.Button("", DeleteMarked, true);
        FillLevels();
        Update();
    }

    IEnumerable<GroupVm> Shown => (Groups.ItemsSource as IEnumerable<GroupVm>) ?? [];

    void FillLevels()
    {
        int was = LevelBox.SelectedIndex;
        LevelBox.Items.Clear();
        LevelBox.Items.Add(new ComboBoxItem { Content = $"All ({_all.Count})" });
        foreach (var g in _all.GroupBy(g => g.Group.Level).OrderByDescending(g => g.Key))
            LevelBox.Items.Add(new ComboBoxItem { Content = $"{PreviewModel.LevelText(g.Key)} ({g.Count()})", Tag = g.Key });
        LevelBox.SelectedIndex = was >= 0 && was < LevelBox.Items.Count ? was : 0;
    }

    void Level_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LevelBox.SelectedItem is ComboBoxItem i) Groups.ItemsSource = _all.Where(g => i.Tag is not MatchLevel l || g.Group.Level == l).ToList();
    }

    void Update()
    {
        if (DeleteButton is null) return;
        int n = _all.Sum(g => g.Files.Count(f => f.Delete));
        DeleteButton.Content = $"Delete {n} marked…";
        DeleteButton.IsEnabled = n > 0;
    }

    void Suggest_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in Shown.Where(g => g.Group.Level >= MatchLevel.CompressedCopy)) foreach (var f in g.Files) f.Delete = !f.IsBest;
        if (Shown.Any(g => g.Group.Level < MatchLevel.CompressedCopy)) _main.Say("Possible matches were not marked, because they might be different photos. Decide those yourself.");
    }

    void Clear_Click(object sender, RoutedEventArgs e) { foreach (var g in _all) foreach (var f in g.Files) f.Delete = false; }

    static GroupVm Of(object sender) => (GroupVm)((FrameworkElement)sender).DataContext;

    void Ignore_Click(object sender, RoutedEventArgs e) => Ignore([Of(sender)]);
    void IgnoreAll_Click(object sender, RoutedEventArgs e) => Ignore(Shown.ToList());
    void IgnoreFolders_Click(object sender, RoutedEventArgs e) { var key = Of(sender).FolderKey; Ignore(_all.Where(g => g.FolderKey == key).ToList()); }

    async void Ignore(List<GroupVm> groups)
    {
        if (!await _main.Ignore(groups.Select(g => g.Group).ToList())) return;
        _all = _all.Except(groups).ToList();
        FillLevels();
        Update();
        if (_all.Count == 0) Sub.Text = "Nothing left to review.";
    }

    void Compare_Click(object sender, RoutedEventArgs e) => _main.Compare(Of(sender).Group.Files.Select(f => f.Path).ToList());
    void Tags_Click(object sender, RoutedEventArgs e) { var g = Of(sender).Group; var best = g.SuggestedBest; _main.AddMissingTags(g.Files.Where(f => f != best).Select(f => f.Path).ToList(), best.Path); }
    void Jump_Click(object sender, RoutedEventArgs e) => _main.JumpTo(Of(sender).Group.Files.Select(f => f.Path).ToList());

    void DeleteMarked()
    {
        var whole = _all.Where(g => g.Files.All(f => f.Delete)).ToList();
        if (whole.Count > 0 && MessageBox.Show(Window.GetWindow(this)!, $"In {whole.Count} group(s), every copy is marked, so no copy of those photos would be left.\n\nContinue to the dry run anyway?", "Every copy is marked", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _main.DeletePaths(_all.SelectMany(g => g.Files).Where(f => f.Delete).Select(f => f.Row.Path).ToList());
    }

    public sealed class GroupVm(DuplicateGroup group, ThumbnailLoader thumbs, bool canIgnore, Action changed)
    {
        public DuplicateGroup Group => group;
        public string Title => $"{PreviewModel.LevelText(group.Level)}, {group.Files.Count} copies. {group.Evidence}";
        public List<FileVm> Files { get; } = group.Files.Select(f => new FileVm(new Row(f.Path, false, f, thumbs), f == group.SuggestedBest && group.Level != MatchLevel.Exact && !group.Edited, f == group.SuggestedBest, changed)).ToList();
        public Visibility CompareVisibility => group.Level == MatchLevel.Exact ? Visibility.Collapsed : Visibility.Visible;
        public Visibility TagsVisibility { get; } = group.Files.Any(f => f != group.SuggestedBest && KnowsMore(f.Info, group.SuggestedBest.Info)) ? Visibility.Visible : Visibility.Collapsed;
        static bool KnowsMore(MediaInfo? a, MediaInfo? b) => a is not null && b is not null &&
            (a is { Taken: not null, LowConfidenceDate: false, TakenFrom: DateSource.Embedded or DateSource.Sidecar or DateSource.Takeout } && b is not { LowConfidenceDate: false, TakenFrom: DateSource.Embedded or DateSource.Sidecar }
            || a.HasGps && !b.HasGps || a.Keywords.Except(b.Keywords, StringComparer.OrdinalIgnoreCase).Any(k => !k.StartsWith("approximate date:", StringComparison.OrdinalIgnoreCase)) || a.Title is not null && b.Title is null || a.Rating is not null && b.Rating is null);
        public Visibility IgnoreVisibility => canIgnore ? Visibility.Visible : Visibility.Collapsed;
        public string FolderKey { get; } = string.Join("|", group.Files.Select(f => f.Folder.ToUpperInvariant()).Distinct().Order());
    }

    public sealed class FileVm(Row row, bool showBest, bool isBest, Action changed) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Row Row => row;
        public bool IsBest => isBest;
        public string BestText => showBest ? "Suggested best" : "";
        public string Facts => string.Join("  ·  ", new[] { row.Damage is null ? "" : "DAMAGED", row.SizeText, row.DimensionsText, row.TakenText, row.GpsText.Length > 0 ? "GPS" : "" }.Where(s => s.Length > 0));
        bool _delete;
        public bool Delete { get => _delete; set { if (_delete == value) return; _delete = value; PropertyChanged?.Invoke(this, new(nameof(Delete))); changed(); } }
    }
}
