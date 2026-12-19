using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>Each original beside its upgraded copy, with the question what to do with the original.</summary>
public partial class ReviewView : UserControl
{
    const string Later = "Decide later", Keep = "Keep the original too", Delete = "Delete the original", Discard = "Discard the new file";
    readonly List<Pair> _pairs;

    public Button ApplyButton { get; }

    /// <param name="apply">Gets the reviews that are settled, and the files to delete through the usual dry run.</param>
    public ReviewView(MainWindow main, IEnumerable<Catalog.Review> reviews, Action<List<Catalog.Review>, List<string>> apply)
    {
        InitializeComponent();
        ApplyButton = OverlayWindow.Button("", () => apply(_pairs!.Where(p => p.Choice == Keep).Select(p => p.Review).ToList(),
            [.. Dvd.FilesOf(_pairs!.Where(p => p.Choice == Delete).Select(p => p.Review.Original).ToList()), .. _pairs!.Where(p => p.Choice == Discard).Select(p => p.Review.Upgraded)]), true);
        var all = reviews.ToList();
        _pairs = all.Select(r => new Pair(r, main.Thumbs, main.Rules.IsProtected(r.Original), all.Count(x => Dvd.IsImage(r.Original) && PathRules.Same(x.Original, r.Original)), Update)).ToList();
        List.ItemsSource = _pairs;
        Update();
    }

    void Update()
    {
        int n = _pairs is null ? 0 : _pairs.Count(p => p.Choice != Later), gone = n == 0 ? 0 : _pairs!.Count(p => p.Choice is Delete or Discard);
        ApplyButton.Content = gone > 0 ? $"Apply {n} choice(s), preview {gone} deletion(s)…" : $"Apply {n} choice(s)";
        ApplyButton.IsEnabled = n > 0;
    }

    void Bulk(string choice) { foreach (Pair p in List.SelectedItems) if (p.Options.Contains(choice)) p.Choice = choice; }
    void BulkKeep_Click(object s, RoutedEventArgs e) => Bulk(Keep);
    void BulkDelete_Click(object s, RoutedEventArgs e) => Bulk(Delete);
    void SelectAll_Click(object s, RoutedEventArgs e) => List.SelectAll();

    static Pair Of(object s) => (Pair)((FrameworkElement)s).DataContext;
    void PlayOriginal_Click(object s, RoutedEventArgs e) => Open(Of(s).Review.Original);
    void PlayNew_Click(object s, RoutedEventArgs e) { if (Open(Of(s).Review.Upgraded)) Of(s).Opened = true; }

    bool Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); return true; }
        catch (Win32Exception e) { MessageBox.Show(Window.GetWindow(this)!, "Windows could not open this video: " + e.Message, "Family Photo Consolidator"); return false; }
    }

    public sealed class Pair(Catalog.Review review, ThumbnailLoader thumbs, bool isProtected, int filmsHere, Action changed) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Catalog.Review Review => review;
        public Row Original { get; } = Make(review.Original, thumbs);
        public Row Upgraded { get; } = Make(review.Upgraded, thumbs);
        static Row Make(string path, ThumbnailLoader t) => new(path, false, Scanner.Describe(path), t);
        /// <summary>The original may be a whole DVD, or one of several films in an image.</summary>
        public string OriginalName { get; } = Dvd.IsFile(review.Original) ? Path.GetFileName(Dvd.Home(review.Original)) : Path.GetFileName(review.Original);
        readonly string? _facts = Facts(review.Original, filmsHere);
        public string OriginalFacts => _facts ?? $"{Original.TypeText}, {Original.SizeText}";
        static string? Facts(string path, int filmsHere)
        {
            if (!Dvd.IsFile(path) && !Dvd.IsImage(path)) return null;
            int films = Dvd.Films(path).Count;
            if (Dvd.IsFile(path)) return $"DVD folder, {Dvd.Size(path) / 1e6:N0} MB" + (films > 1 ? $". Deletes this film only; the DVD holds {films}" : "");
            return $"DVD image, {new FileInfo(path).Length / 1e6:N0} MB" + (films > filmsHere ? $". It holds {films} films, and only {filmsHere} are on this list" : "");
        }
        public string UpgradedFacts => $"{Upgraded.TypeText}, {Upgraded.SizeText}";
        public string[] Options { get; } = isProtected ? [Later, Keep, Discard] : [Later, Keep, Delete, Discard];
        string _choice = Later;
        public string? Choice { get => _choice; set { if (value is null || value == _choice) return; _choice = value; PropertyChanged?.Invoke(this, new(nameof(Choice))); changed(); } }
        bool _opened;
        public bool Opened { get => _opened; set { _opened = value; PropertyChanged?.Invoke(this, new(nameof(OpenedText))); } }
        public string OpenedText => (_opened ? "New file was opened" : "New file not opened yet") + (isProtected ? ". The original is Protected, so it cannot be deleted" : "");
    }
}
