using System.ComponentModel;
using System.Globalization;
using System.Windows.Media.Imaging;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>How a file looks in a dry run. Every state also has words, so color is never the only signal.</summary>
public enum Mark { None, Ghost, Leaving, Renamed, Deleted, Skipped, Undecided, Copied, Replaced, Changed }

/// <summary>One line in a pane.</summary>
public sealed class Row(string path, bool isFolder, FileRecord? record, ThumbnailLoader thumbs) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Changed(string? name = null) => PropertyChanged?.Invoke(this, new(name));

    public string Path { get; } = path;
    public bool IsFolder { get; } = isFolder;
    public FileRecord? Record { get; } = record;
    public bool IsGhost => Mark == Mark.Ghost;

    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } n ? n : Path;
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string ShortFolder => Shorten(Folder);
    public string TinyFolder => Shorten(Folder, 28);

    /// <summary>Keeps the end of a long folder path, which is the part that tells folders apart.</summary>
    public static string Shorten(string folder, int max = 48)
    {
        if (folder.Length <= max) return folder;
        var parts = folder.Split('\\');
        string end = parts[^1];
        for (int i = parts.Length - 2; i > 0 && end.Length + parts[i].Length + 3 <= max; i--) end = parts[i] + "\\" + end;
        return "…\\" + end;
    }

    // ---- dry run ----
    public Mark Mark { get; private set; }
    public string? NewName { get; private set; }
    public string? PreviewText { get; private set; }
    public string ShownName => NewName ?? Name;
    public string OldName => NewName is null ? "" : Name;
    public double Fade => Mark switch { Mark.Ghost or Mark.Leaving => 0.5, Mark.Skipped => 0.65, _ => 1 };
    /// <summary>Waiting for a choice, about to be overwritten, or not possible.</summary>
    public bool NeedsAttention => Mark is Mark.Undecided or Mark.Replaced || Mark == Mark.Skipped && PreviewText?.StartsWith('\u26D4') == true;
    public bool Struck => Mark == Mark.Deleted;

    /// <summary>Old values by column, shown struck through beside the new ones.</summary>
    public OldValues Was { get; private set; } = OldValues.None;
    IReadOnlyDictionary<TagField, FieldChange>? _changes;
    public sealed class OldValues(Dictionary<string, string> v) { public static readonly OldValues None = new([]); public string this[string column] => v.GetValueOrDefault(column, ""); }

    public static readonly (TagField Field, string Column)[] Columns = [(TagField.Taken, "Taken"), (TagField.Gps, "GPS"), (TagField.Model, "Camera"), (TagField.Rating, "Rating"), (TagField.Keywords, "Keywords")];

    public static string Label(TagField f) => f switch { TagField.Taken => "Date taken", TagField.Gps => "GPS", TagField.Make => "Camera make", TagField.Model => "Camera model", _ => f.ToString() };

    string Pending(TagField f, string now) => _changes is not null && _changes.TryGetValue(f, out var c) ? c.New is null ? "(removed)" : Show(f, c.New) : now;

    /// <summary>A stored value the way the columns show it.</summary>
    public static string Show(TagField f, string v)
    {
        if (f == TagField.Taken) { var s = v.TrimStart('?', ' '); return TagMap.ParseDate(s) is { } d ? (v[0] == '?' ? "? " : "") + d.ToString("g") : v; }
        if (f == TagField.Rating) return int.TryParse(v, out var n) ? new string('\u2605', n) : v;
        if (f == TagField.Gps) return TagMap.ParseGps(v) is { } g ? PlaceAndPoint(g.Lat, g.Lon) : v;
        return v.ReplaceLineEndings(" ");
    }

    static string Point(double lat, double lon) => string.Create(CultureInfo.InvariantCulture, $"{lat:F4}, {lon:F4}");
    /// <summary>The nearest town, or the coordinates when there is none or the list is still loading.</summary>
    public static string PlaceName(double lat, double lon) => Places.IsReady && Places.Near(lat, lon) is { } p ? p.Short : Point(lat, lon);
    public static string PlaceAndPoint(double lat, double lon) => Places.IsReady && Places.Near(lat, lon) is { } p ? $"{p.Short} ({Point(lat, lon)})" : Point(lat, lon);

    public void SetPreview(Mark mark, string? text = null, string? newName = null, IReadOnlyDictionary<TagField, FieldChange>? changes = null)
    {
        if (mark == Mark && text == PreviewText && newName == NewName && changes == _changes) return;
        (Mark, PreviewText, NewName, _changes) = (mark, text, newName, changes);
        Was = changes is null ? OldValues.None : new(Columns.Where(c => changes.TryGetValue(c.Field, out var x) && x.Old is not null).ToDictionary(c => c.Column, c => "  " + Show(c.Field, changes[c.Field].Old!)));
        Changed();
    }

    // ---- columns ----
    MediaInfo? I => Record?.Info;
    public string Icon => IsFolder ? "" : Record?.Kind switch { MediaKind.Video => "", MediaKind.Photo or MediaKind.Raw => "", _ => "" };
    public string TypeText => IsFolder ? "Folder" : System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public string SizeText => IsFolder || Record is null ? "" : FormatSize(Record.Size);
    public string ModifiedText => Record is null ? "" : Record.ModifiedUtc.ToLocalTime().ToString("g");
    public string CreatedText => Record is null ? "" : Record.CreatedUtc.ToLocalTime().ToString("g");
    public string TakenText => Pending(TagField.Taken, NowTaken);
    string NowTaken => I is not { Taken: { } t } ? ""
        : I.ApproximateTo == "year" ? $"{t.Year} (approx.)" : I.ApproximateTo == "month" ? $"{t:yyyy-MM} (approx.)"
        : I.LowConfidenceDate ? $"? {t:g}" : t.ToString("g");
    public string? TakenHint => I is null ? null : I.TakenFrom switch
    {
        DateSource.Embedded => I.LowConfidenceDate ? "Probably the date of scanning" : "From the file's own date taken",
        DateSource.Sidecar => "From a sidecar file", DateSource.Takeout => "From Google Takeout",
        DateSource.FileName => "From the file name", DateSource.FolderName => "From the folder name",
        DateSource.FileModified => "Only a guess, from the file's modified date", _ => null
    };
    public string GpsText => Pending(TagField.Gps, I is { HasGps: true } ? PlaceName(I.Latitude!.Value, I.Longitude!.Value) : I?.GpsProblem is not null ? "\u26A0 Not valid" : NoGps ? "none" : "");
    /// <summary>A photo or video whose details were read and hold no location.</summary>
    bool NoGps => I is { HasGps: false } && !IsFolder && Record?.Kind is MediaKind.Photo or MediaKind.Raw or MediaKind.Video;
    public bool GpsMissing => GpsText == "none";
    public string? GpsHint => I is { HasGps: true } ? (Places.IsReady && Places.Near(I.Latitude!.Value, I.Longitude!.Value) is { } p ? p.Full + "\n" : "") + Point(I.Latitude!.Value, I.Longitude!.Value) : I?.GpsProblem;
    public string CameraText => Pending(TagField.Model, I?.Camera ?? "");
    public string MpText => I is { Width: > 0 } ? $"{I.MegaPixels:F1} MP" : "";
    public string DimensionsText => I is { Width: > 0 } ? $"{I.Width} × {I.Height}" : "";
    public string DurationText => I?.DurationSeconds is { } s ? TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "";
    public string RatingText => Pending(TagField.Rating, I?.Rating is { } r ? new string('★', r) : "");
    public string KeywordsText => Pending(TagField.Keywords, I is null ? "" : string.Join(", ", I.Keywords));

    string? _note;
    /// <summary>Shown while the map is open, such as "No location".</summary>
    public string? Note { get => _note; set { if (_note != value) { _note = value; Changed(nameof(StatusText)); } } }
    string? _badge;
    public string? Badge { get => _badge; set { if (_badge != value) { _badge = value; Changed(); } } }
    public string? BadgeHint { get; set; }
    /// <summary>The matching file shown in the other pane's preview.</summary>
    public string? MatchPath { get; set; }
    public MatchLevel BadgeLevel { get; set; }
    /// <summary>True once the file has really been compared with the collections.</summary>
    public bool BadgeChecked { get; set; }
    public string? Damage => I?.Damage;
    public string StatusText => PreviewText ?? (Damage is null ? null : "\u26A0 Damaged" + (Badge is null ? ": cut off" : ". " + Badge)) ?? Note ?? Badge ?? (Record?.OnlineOnly == true ? "Online only" : I?.Error is { } e ? "Damaged? " + e : "");

    public IComparable SortValue(string column) => column switch
    {
        "Taken" => I?.Taken ?? DateTime.MinValue,
        "Modified" => Record?.ModifiedUtc ?? DateTime.MinValue,
        "Created" => Record?.CreatedUtc ?? DateTime.MinValue,
        "Size" => Record?.Size ?? 0,
        "MP" or "Dimensions" => I?.MegaPixels ?? 0,
        "Duration" => I?.DurationSeconds ?? 0,
        "Rating" => I?.Rating ?? 0,
        "GPS" => GpsText, "Camera" => CameraText, "Type" => TypeText, "Keywords" => KeywordsText,
        "Status" => StatusText, "Folder" => Folder,
        _ => ShownName
    };

    public bool Contains(string filter) =>
        new[] { ShownName, Name, TakenText, CameraText, GpsText, GpsHint ?? "", TypeText, SizeText, KeywordsText, StatusText, Folder }.Any(v => v.Contains(filter, StringComparison.CurrentCultureIgnoreCase));

    // ---- picture ----
    BitmapSource? _thumb;
    bool _asked;
    public BitmapSource? Thumb
    {
        get
        {
            if (!_asked && !IsFolder && !IsGhost && Record is { IsMedia: true, OnlineOnly: false })
            {
                _asked = true;
                thumbs.Load(Record, b => { _thumb = b; Changed(nameof(Thumb)); });
            }
            return _thumb;
        }
    }

    public static string FormatSize(long b) => b switch
    {
        < 1024 => $"{b} B", < 1 << 20 => $"{b / 1024.0:F0} KB", < 1 << 30 => $"{b / 1048576.0:F1} MB", _ => $"{b / 1073741824.0:F1} GB"
    };
}

/// <summary>Loads thumbnails in the background, newest request first, and keeps recent ones in memory.</summary>
public sealed class ThumbnailLoader
{
    const int Side = 256, Keep = 1500;
    readonly object _lock = new();
    readonly Stack<(FileRecord File, Action<BitmapSource?> Done)> _queue = new();
    readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource? Image)>> _cache = new(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<(string Key, BitmapSource? Image)> _recent = new();
    int _workers;

    static string KeyOf(FileRecord f) => f.Path + "|" + f.ModifiedUtc.Ticks;

    public void Load(FileRecord f, Action<BitmapSource?> done)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(KeyOf(f), out var hit)) { Post(done, hit.Value.Image); return; }
            _queue.Push((f, done));
            if (_workers < 3) { _workers++; Task.Run(Work); }
        }
    }

    static void Post(Action<BitmapSource?> done, BitmapSource? b) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => done(b), System.Windows.Threading.DispatcherPriority.Background);

    void Work()
    {
        while (true)
        {
            (FileRecord File, Action<BitmapSource?> Done) job;
            lock (_lock)
            {
                if (_queue.Count == 0) { _workers--; return; }
                job = _queue.Pop();
            }
            BitmapSource? image = null;
            try { image = Imaging.Load(job.File.Path, Side, job.File.Info?.Orientation ?? MetadataReader.Read(job.File).Orientation); }
            catch (Exception) { /* a picture that cannot be shown is not an error worth interrupting for */ }
            lock (_lock)
            {
                var key = KeyOf(job.File);
                if (!_cache.ContainsKey(key)) _cache[key] = _recent.AddFirst((key, image));
                while (_recent.Count > Keep) { _cache.Remove(_recent.Last!.Value.Key); _recent.RemoveLast(); }
            }
            Post(job.Done, image);
        }
    }
}
