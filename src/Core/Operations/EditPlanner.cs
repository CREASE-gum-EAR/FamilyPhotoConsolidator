using System.Globalization;

namespace PhotoConsolidator.Core;

public enum DateMode { None, Set, SetDateOnly, ApproximateYear, ApproximateMonth, Shift, Sequence, FromFile, LabelZone, ConvertZone, VideoClockWasLocal, FileModified, FileCreated }

/// <summary>What the user filled in on the Tags or Date form.</summary>
public sealed record EditOptions
{
    /// <summary>New text values; an empty string removes the tag. Fields the user left alone are not in here.</summary>
    public Dictionary<TagField, string> Values { get; init; } = [];
    /// <summary>The same for tags given by their exact name.</summary>
    public Dictionary<string, string> Raw { get; init; } = [];
    public string[] AddKeywords { get; init; } = [];
    public string[] RemoveKeywords { get; init; } = [];
    public bool ReplaceExisting { get; init; }

    public DateMode Date { get; init; }
    public DateTime When { get; init; }
    public TimeSpan Amount { get; init; }
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    /// <summary>For converting: the zone the clock was set to.</summary>
    public TimeZoneInfo FromZone { get; init; } = TimeZoneInfo.Local;

    /// <summary>For FromFile: how each name is to be read, as confirmed by the user. A name that is not in here is not used.</summary>
    public IReadOnlyDictionary<string, NameReading> Names { get; init; } = new Dictionary<string, NameReading>();
    /// <summary>For FromFile: where the name gives nothing, use the Takeout file or a full date in the folder name.</summary>
    public bool ElseFolder { get; init; }

    /// <summary>Asked every time: should the file's own dates follow the date taken? Otherwise they stay as they are.</summary>
    public bool MatchFileTimes { get; init; }
    /// <summary>Put old video formats into a container that can hold tags. If false, use a sidecar.</summary>
    public bool UpgradeVideos { get; init; } = true;
}

public enum FavoriteAs { Nothing, Keyword, FiveStars }

/// <summary>The edit worked out for one file.</summary>
public sealed class FileEdit
{
    public List<FieldChange> Changes { get; init; } = [];
    public List<RawChange> Raw { get; set; } = [];
    public StepKind Step { get; set; } = StepKind.Edit;
    /// <summary>The file that is written; differs from the source for sidecars and upgrades.</summary>
    public string Target { get; set; } = "";
    /// <summary>The sidecar as it was during the dry run, if that is the file being edited.</summary>
    public FileRecord? TargetAsPreviewed { get; set; }
    public EditPayload? Payload { get; set; }
    public string? Blocked { get; set; }
    public string? Note { get; set; }
    /// <summary>For a DVD image: which film in it.</summary>
    public int Film { get; init; }
    /// <summary>Why there is nothing to do for this file.</summary>
    public string? WhyNot { get; set; }
}

public sealed partial class Planner
{
    public OperationPlan Edit(IEnumerable<string> selection, EditOptions o, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var sel = Expand(selection, false, ct);
        var files = sel.Files.Select(p => p.File).Where(f => f.IsMedia).ToList();
        if (files.Count == 0) throw new InvalidOperationException("There are no photos or videos in the selection.");
        indexer.LoadInfo(files, progress, ct);
        var order = files.OrderBy(f => f.Info?.Taken ?? DateTime.MaxValue).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select((f, n) => (f, n)).ToDictionary(x => x.f, x => x.n);
        var states = ReadStates(files, progress, ct);
        var items = files.Select(f => (f, Work(f, states[f.Path], Wanted(f, states[f.Path], o, order[f]), o, ct, raw: WantedRaw(states[f.Path], o)))).ToList();
        bool dates = o.Date != DateMode.None;
        foreach (var (f, e) in items.Where(i => i.Item2.Changes.Count == 0 && i.Item2.Raw.Count == 0))
            e.WhyNot ??= o.Date switch
            {
                DateMode.Shift or DateMode.LabelZone or DateMode.ConvertZone => "No reliable date to correct",
                DateMode.VideoClockWasLocal => f.Kind == MediaKind.Video ? "No reliable date to correct" : "Not a video",
                DateMode.FromFile when !HasOwnDate(f) || o.ReplaceExisting => o.Names.ContainsKey(f.Path) ? "The name does not fit the confirmed pattern" : "No confirmed date in the name",
                DateMode.FileModified or DateMode.FileCreated when !HasOwnDate(f) || o.ReplaceExisting => "The file's time is not a plausible date",
                DateMode.None when o.ReplaceExisting => "Already like this",
                _ => "Already has a value"
            };
        return EditPlan($"{(dates ? "Set date taken on" : "Edit tags of")} {items.Count} file(s)", items, o, rules, sel.Notes);
    }

    /// <summary>What the tag form starts from.</summary>
    public sealed record TagSnapshot(List<FileRecord> Files, Dictionary<string, TagState> States, List<string> KnownKeywords);

    public TagSnapshot ReadTags(IEnumerable<string> selection, bool withTags, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var files = Expand(selection, false, ct).Files.Select(p => p.File).Where(f => f.IsMedia).ToList();
        if (files.Count == 0) throw new InvalidOperationException("There are no photos or videos in the selection.");
        indexer.LoadInfo(files, progress, ct);
        return new(files, withTags ? ReadStates(files, progress, ct) : [], withTags ? indexer.Catalog.KeywordsInUse() : []);
    }

    /// <summary>Sets, moves or removes locations. Null removes. Files that belong to a photo get the same location.</summary>
    public OperationPlan Locate(IReadOnlyDictionary<string, (double Lat, double Lon)?> where, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var sel = Expand(where.Keys, false, ct);
        var media = sel.Files.Where(p => p.File.IsMedia).ToList();
        if (media.Count == 0) throw new InvalidOperationException("There are no photos or videos in the selection.");
        var paths = where.ToDictionary(w => PathRules.Normalize(w.Key), w => w.Value, StringComparer.OrdinalIgnoreCase);
        var byKey = media.Where(p => paths.ContainsKey(p.File.Path)).GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => paths[g.First().File.Path], StringComparer.OrdinalIgnoreCase);
        var files = media.Select(p => p.File).ToList();
        indexer.LoadInfo(files, progress, ct);
        var states = ReadStates(files, progress, ct);
        var o = new EditOptions { ReplaceExisting = true };
        var items = media.Select(p =>
        {
            var to = paths.TryGetValue(p.File.Path, out var own) ? own : byKey[p.Key];
            var (old, v) = (states[p.File.Path].Value(TagField.Gps), to is { } g ? TagMap.GpsText(g.Lat, g.Lon) : null);
            var e = Work(p.File, states[p.File.Path], TagMap.Same(TagField.Gps, v, old) ? [] : [new FieldChange(TagField.Gps, old, v)], o, ct);
            e.WhyNot = v is null ? "Has no location" : "Already there";
            return (p.File, e);
        }).ToList();
        return EditPlan($"{(where.Values.All(v => v is null) ? "Remove location of" : "Set location of")} {items.Count} file(s)", items, o, rules, sel.Notes);
    }

    /// <summary>The films on the DVDs in the selection, with their length.</summary>
    public List<(Dvd.Film Film, double? Seconds)> DvdFilms(IEnumerable<string> selection, CancellationToken ct = default) =>
        Expand(selection, true, ct).Files.Select(p => p.File).Where(f => !f.OnlineOnly && (Dvd.IsImage(f.Path) || Dvd.IsFile(f.Path)))
            .DistinctBy(f => Dvd.IsImage(f.Path) ? f.Path : f.Folder, StringComparer.OrdinalIgnoreCase).SelectMany(f => Dvd.Films(f.Path)).Select(f => (f, Containers.Measure(f.Path, f.Number)?.Seconds)).ToList();

    /// <summary>A DVD becomes one ordinary video per film, named after the disc and put beside it.</summary>
    static string FilmTarget(Dvd.Film f, int films, string extension)
    {
        var dvd = f.Dvd.TrimEnd('\\');
        var name = Dvd.IsImage(dvd) ? Path.GetFileNameWithoutExtension(dvd) : Path.GetFileName(dvd);
        return FreeName(Path.Combine(Path.GetDirectoryName(dvd) ?? dvd, name + (films > 1 ? $" - film {f.Number}" : "") + extension));
    }

    /// <summary>Puts old video formats into MP4 or MOV, carrying over what is known about them. The originals stay.</summary>
    /// <param name="films">The films to take from DVDs, as chosen by the user. Null takes all of them.</param>
    public OperationPlan Upgrade(IEnumerable<string> selection, FolderRules rules, IReadOnlyCollection<Dvd.Film>? films = null, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var sel = Expand(selection, true, ct);
        var files = sel.Files.Select(p => p.File).Where(f => TagMap.HomeOf(f) == TagHome.NeedsUpgrade).ToList();
        var discs = sel.Files.Select(p => p.File).Where(f => Dvd.IsImage(f.Path) || Dvd.IsFile(f.Path)).DistinctBy(f => Dvd.IsImage(f.Path) ? f.Path : f.Folder, StringComparer.OrdinalIgnoreCase).SelectMany(f => Dvd.Films(f.Path)).ToList();
        var chosen = discs.Where(f => films is null || films.Contains(f)).Select(f => (Film: f, Of: discs.Count(d => d.Dvd.Equals(f.Dvd, StringComparison.OrdinalIgnoreCase)), File: Scanner.Describe(f.Path)!)).ToList();
        if (files.Count + chosen.Count == 0) throw new InvalidOperationException("There are no older videos (AVI, MTS, MKV, WMV, MPG, old QuickTime MOV) or DVDs in the selection.");
        indexer.LoadInfo([.. files, .. chosen.Select(c => c.File).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)], progress, ct);
        var states = ReadStates([.. files, .. chosen.Select(c => c.File).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)], progress, ct);
        var o = new EditOptions();
        if (chosen.Count > 0) sel.Notes.Add("DVD menus are not carried over" + (discs.Count > chosen.Count ? $", and neither are the {discs.Count - chosen.Count} film(s) you did not choose" : "") + ".");
        return EditPlan($"Upgrade container of {files.Count + chosen.Count} video(s)", [.. files.Select(f => (f, Work(f, states[f.Path], [], o, ct, alwaysUpgrade: true))),
            .. chosen.Select(c => (c.File, Work(c.File, states[c.File.Path], [], o, ct, alwaysUpgrade: true, film: c.Film, films: c.Of)))], o, rules, sel.Notes);
    }

    /// <summary>Fills in dates, places and descriptions from Takeout on the matching photos in the target folder.</summary>
    public OperationPlan ImportTakeout(IEnumerable<string> selection, string target, bool replace, FavoriteAs favorites, TimeZoneInfo zone, bool matchFileTimes, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var sel = Expand(selection, false, ct);
        target = PathRules.Normalize(target);
        var source = sel.Files.Select(p => p.File).Where(f => f.IsMedia).ToList();
        var existing = Scanner.Files(target, true, sel.Notes.Count > 999 ? null : new List<ScanProblem>(), ct).ToList();
        var details = source.GroupBy(f => f.Folder, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => Takeout.PairJson(Directory.EnumerateFiles(g.Key))).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var withJson = source.Where(f => details.ContainsKey(f.Path)).ToList();
        if (withJson.Count == 0) throw new InvalidOperationException("No Google Takeout .json files were found beside the selected photos.");
        var matches = new Matcher(indexer).Match(withJson, existing, true, progress, ct);
        var chosen = new Dictionary<string, (FileRecord File, TakeoutDetails Info)>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in withJson)
            if (matches.GetValueOrDefault(f.Path) is { Level: > MatchLevel.Possible } m && Takeout.Parse(details[f.Path]) is { } d) chosen.TryAdd(m.Existing.Path, (m.Existing, d));
        int unsure = withJson.Count(f => matches.GetValueOrDefault(f.Path)?.Level == MatchLevel.Possible), none = withJson.Count(f => !matches.ContainsKey(f.Path));
        if (unsure > 0) sel.Notes.Add($"{unsure} Takeout photo(s) only possibly match and are not used.");
        if (none > 0) sel.Notes.Add($"{none} Takeout photo(s) have no match in {target}.");
        if (chosen.Count == 0) throw new InvalidOperationException("None of these photos has a confirmed match in the other folder.");

        var files = chosen.Values.Select(c => c.File).ToList();
        indexer.LoadInfo(files, progress, ct);
        var states = ReadStates(files, progress, ct);
        var o = new EditOptions { ReplaceExisting = replace, MatchFileTimes = matchFileTimes, Zone = zone };
        var items = chosen.Values.Select(c =>
        {
            var (f, d) = c;
            var now = states[f.Path];
            var changes = new List<FieldChange>();
            if (d.TakenUtc is { } utc && (replace || !HasOwnDate(f)))
            {
                var local = Zones.FromUtc(utc, zone);
                if (!(f.Info?.TakenFrom == DateSource.Embedded && f.Info.Taken is { } t && Math.Abs((t - local).TotalSeconds) < 1))
                    changes.Add(new(TagField.Taken, Shown(f), TagMap.DateText(local)) { Offset = Zones.Offset(zone, local), DropFractions = true });
            }
            void Add(TagField field, string? v) { var old = now.Value(field); if (v is not null && (old is null || replace || field == TagField.Gps && f.Info?.GpsProblem is not null) && !TagMap.Same(field, v, old)) changes.Add(new(field, old, v)); }
            if (d.Latitude is { } la && d.Longitude is { } lo) Add(TagField.Gps, TagMap.GpsText(la, lo));
            Add(TagField.Caption, d.Description);
            if (d.Favorite && favorites == FavoriteAs.FiveStars) Add(TagField.Rating, "5");
            if (d.Favorite && favorites == FavoriteAs.Keyword && !now.Keywords.Contains("Google favorite", StringComparer.OrdinalIgnoreCase))
                changes.Add(new(TagField.Keywords, now.Value(TagField.Keywords), string.Join("; ", now.Keywords.Append("Google favorite"))));
            return (f, Work(f, now, changes, o, ct));
        }).ToList();
        return EditPlan($"Import Takeout details into {items.Count} file(s)", items, o, rules, sel.Notes);
    }

    /// <summary>Gives one copy of a photo the tags that only its other copies have. Nothing it already has is replaced.</summary>
    public OperationPlan AddMissingTags(IReadOnlyList<string> from, string to, FolderRules rules, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        var target = Scanner.Describe(to) ?? throw new InvalidOperationException("That copy is no longer there.");
        var givers = from.Select(Scanner.Describe).OfType<FileRecord>().ToList();
        indexer.LoadInfo([.. givers, target], progress, ct);
        var states = ReadStates([.. givers, target], progress, ct);
        var changes = new List<FieldChange>();
        foreach (var g in givers)
            foreach (var c in Missing(g, states[g.Path], target, states[to]))
                if (changes.FindIndex(x => x.Field == c.Field) is var at && at < 0) changes.Add(c);
                else if (c.Field == TagField.Keywords) changes[at] = c with { New = string.Join("; ", TagMap.SplitKeywords(changes[at].New + "; " + c.New)) };
        var o = new EditOptions { UpgradeVideos = false };
        var e = Work(target, states[to], changes, o, ct);
        e.WhyNot = "It already has everything the other copies have";
        return EditPlan($"Add missing tags to {target.Name}", [(target, e)], o, rules, []);
    }

    /// <summary>Prepares the choice "add the missing tags to the existing copy" wherever it would make a difference.</summary>
    void FindGifts(OperationPlan plan, IProgress<Progress>? progress, CancellationToken ct)
    {
        var items = plan.Items.Where(i => i.Match is { Level: not MatchLevel.Exact } && i.Source.IsMedia).ToList();
        if (items.Count == 0 || !Tools.HasExifTool) return;
        var states = ReadStates(items.SelectMany(i => new[] { i.Source, i.Match!.Existing }).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(), progress, ct);
        var o = new EditOptions { UpgradeVideos = false };
        foreach (var i in items)
        {
            var to = i.Match!.Existing;
            var changes = Missing(i.Source, states[i.Source.Path], to, states[to.Path]);
            if (changes.Count > 0) i.Gift = Work(to, states[to.Path], changes, o, ct);
        }
    }

    /// <summary>What the first photo knows that the second does not.</summary>
    static List<FieldChange> Missing(FileRecord from, TagState a, FileRecord to, TagState b)
    {
        var list = new List<FieldChange>();
        bool date = from.Info is { Taken: not null, LowConfidenceDate: false, TakenFrom: DateSource.Embedded or DateSource.Sidecar or DateSource.Takeout } && !HasOwnDate(to);
        if (date)
        {
            var t = DateTime.SpecifyKind(from.Info!.Taken!.Value, DateTimeKind.Unspecified);
            var text = a.One("ExifIFD:OffsetTimeOriginal", "Keys:CreationDate", "XMP-photoshop:DateCreated");
            var offset = text is { Length: >= 6 } && text[^6] is '+' or '-' && TimeSpan.TryParse(text[^5..], CultureInfo.InvariantCulture, out var x) && x < TimeSpan.FromHours(15) ? text[^6] == '-' ? -x : x : Zones.Offset(TimeZoneInfo.Local, t);
            list.Add(new(TagField.Taken, Shown(to), TagMap.DateText(t)) { Offset = offset, DropFractions = true });
        }
        foreach (var f in Enum.GetValues<TagField>().Where(f => f is not (TagField.Taken or TagField.Keywords)))
            if (b.Value(f) is null && (a.Value(f) ?? (f == TagField.Gps && from.Info is { HasGps: true } i ? TagMap.GpsText(i.Latitude!.Value, i.Longitude!.Value) : null)) is { } v
                && (f != TagField.Gps || from.Info?.GpsProblem is null)) list.Add(new(f, null, v));
        // "Approximate" describes a date, so it only comes along with that date.
        var words = b.Keywords.Concat(a.Keywords.Where(k => date || !k.StartsWith("approximate date:", StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (words.Count > b.Keywords.Length) list.Add(new(TagField.Keywords, b.Value(TagField.Keywords), string.Join("; ", words)));
        return list;
    }

    static Dictionary<string, TagState> ReadStates(List<FileRecord> files, IProgress<Progress>? progress, CancellationToken ct)
    {
        var result = new Dictionary<string, TagState>(StringComparer.OrdinalIgnoreCase);
        var read = files.Where(f => !f.OnlineOnly && f.Size > 0).ToList();
        var sidecars = read.Select(f => (f.Path, Side: SidecarOf(f.Path))).Where(x => File.Exists(x.Side)).ToDictionary(x => x.Path, x => x.Side, StringComparer.OrdinalIgnoreCase);
        int done = 0;
        foreach (var part in read.Chunk(50))
        {
            progress?.Report(new("Reading tags", done, read.Count));
            var got = Tools.ExifTool.Read(part.Select(f => f.Path).Concat(part.Where(f => sidecars.ContainsKey(f.Path)).Select(f => sidecars[f.Path])).ToList(), ct);
            foreach (var f in part)
                if (got.TryGetValue(f.Path, out var s)) result[f.Path] = sidecars.TryGetValue(f.Path, out var x) && got.TryGetValue(x, out var side) ? s.With(side) : s;
            done += part.Length;
        }
        foreach (var f in files) result.TryAdd(f.Path, TagState.Empty);
        return result;
    }

    static string SidecarOf(string path) => File.Exists(Path.ChangeExtension(path, ".xmp")) && !File.Exists(path + ".xmp") && FileTypes.KindOf(path) == MediaKind.Raw ? Path.ChangeExtension(path, ".xmp") : path + ".xmp";

    static bool HasOwnDate(FileRecord f) => f.Info is { Taken: not null, LowConfidenceDate: false, TakenFrom: DateSource.Embedded or DateSource.Sidecar };

    static string? Shown(FileRecord f) => f.Info is { Taken: { } t } i ? i.ApproximateTo switch { "year" => $"{t.Year} (approx.)", "month" => $"{t:yyyy-MM} (approx.)", _ => (i.LowConfidenceDate ? "? " : "") + TagMap.DateText(t) } : null;

    static List<FieldChange> Wanted(FileRecord f, TagState now, EditOptions o, int position)
    {
        var list = new List<FieldChange>();
        foreach (var (field, text) in o.Values)
        {
            var v = text.Trim().Length == 0 ? null : text.Trim();
            var old = now.Value(field);
            if (TagMap.Same(field, v, old) || v is not null && old is not null && !o.ReplaceExisting) continue;
            list.Add(new(field, old, v));
        }

        var words = now.Keywords.Where(k => !o.RemoveKeywords.Contains(k, StringComparer.OrdinalIgnoreCase)).Concat(o.AddKeywords).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (NewDate(f, o, position) is { } d)
        {
            list.Add(new(TagField.Taken, Shown(f), TagMap.DateText(d.Local)) { Offset = d.Offset, DropFractions = o.Date is not (DateMode.Shift or DateMode.LabelZone or DateMode.ConvertZone or DateMode.VideoClockWasLocal) });
            // A shift keeps an approximate date approximate; anything exact makes it exact.
            var mark = o.Date switch { DateMode.ApproximateYear => "approximate date: year", DateMode.ApproximateMonth => "approximate date: month", DateMode.Shift or DateMode.LabelZone or DateMode.ConvertZone => null, _ => d.Mark };
            if (mark is not null)
            {
                words.RemoveAll(k => k.StartsWith("approximate date:", StringComparison.OrdinalIgnoreCase));
                if (mark.Length > 0) words.Add(mark);
            }
        }
        if (!words.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(now.Keywords)) list.Add(new(TagField.Keywords, now.Value(TagField.Keywords), words.Count == 0 ? null : string.Join("; ", words)));
        return list;
    }

    static List<RawChange> WantedRaw(TagState now, EditOptions o)
    {
        var list = new List<RawChange>();
        foreach (var (tag, text) in o.Raw)
        {
            if (TagMap.RawProblem(tag) is { } why) throw new InvalidOperationException($"{tag}: {why}.");
            var (v, old) = (text.Trim().Length == 0 ? null : text.Trim(), now.Raw(tag));
            if (TagMap.SameRaw(v, old) || v is not null && old is not null && !o.ReplaceExisting) continue;
            list.Add(new(tag, old, v));
        }
        return list;
    }

    /// <summary>A date for this file from Takeout or its folder name.</summary>
    public static DateTime? NotInName(FileRecord f) => f.Info is { TakenFrom: DateSource.Takeout, Taken: { } t } ? t : MetadataReader.DateFromName(Path.GetFileName(f.Folder));

    static (DateTime Local, TimeSpan Offset, string Mark)? NewDate(FileRecord f, EditOptions o, int position)
    {
        var old = f.Info?.Taken;
        var name = o.Date == DateMode.FromFile && o.Names.TryGetValue(f.Path, out var reading) ? NameDates.Resolve(f, reading) : null;
        DateTime? local = o.Date switch
        {
            DateMode.Set => o.When,
            DateMode.SetDateOnly => o.When.Date + (old is { } t && !f.Info!.LowConfidenceDate ? t.TimeOfDay : new TimeSpan(12, 0, 0)),
            DateMode.ApproximateYear => new DateTime(o.When.Year, 7, 1, 12, 0, 0),
            DateMode.ApproximateMonth => new DateTime(o.When.Year, o.When.Month, 1, 12, 0, 0),
            DateMode.Sequence => o.When + o.Amount * position,
            DateMode.Shift => Plus(old, o.Amount),
            DateMode.FromFile => name?.Local ?? (o.ElseFolder ? NotInName(f) : null),
            // The file times are instants; the date taken is the clock time where the photo was taken.
            DateMode.FileModified => FromFileTime(f.ModifiedUtc, o.Zone),
            DateMode.FileCreated => FromFileTime(f.CreatedUtc, o.Zone),
            DateMode.LabelZone => old,
            DateMode.ConvertZone => old is { } t && !Zones.IsSkipped(o.FromZone, t) ? Zones.Convert(t, o.FromZone, o.Zone) : null,
            // Such a camera wrote its local time where UTC belongs, so it was shown shifted by this PC's offset.
            DateMode.VideoClockWasLocal => f.Kind == MediaKind.Video && old is { } t ? Zones.ToUtc(t, TimeZoneInfo.Local) : null,
            _ => null
        };
        // Moving a date that is only a guess would turn the guess into a fact.
        bool usesOld = o.Date is DateMode.Shift or DateMode.LabelZone or DateMode.ConvertZone or DateMode.VideoClockWasLocal;
        if (local is not { } l || usesOld && !HasOwnDate(f)) return null;
        if (!o.ReplaceExisting && !usesOld && HasOwnDate(f)) return null;
        l = Plain(l);
        return (new DateTime(l.Ticks - l.Ticks % TimeSpan.TicksPerSecond), Zones.Offset(o.Zone, l), name?.Mark ?? "");

        static DateTime Plain(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
        static DateTime? FromFileTime(DateTime utc, TimeZoneInfo zone)
        {
            // Windows shows 1601 for a missing time, and a time in the future cannot be when the photo was taken.
            if (utc.Year < 1840 || utc > DateTime.UtcNow.AddDays(1)) return null;
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        }
        static DateTime? Plus(DateTime? d, TimeSpan by) { try { return d + by; } catch (ArgumentOutOfRangeException) { return null; } }
    }

    /// <summary>Decides where the tags go and prepares the exact instructions for the executor.</summary>
    static FileEdit Work(FileRecord f, TagState now, List<FieldChange> changes, EditOptions o, CancellationToken ct, bool alwaysUpgrade = false, List<RawChange>? raw = null, Dvd.Film? film = null, int films = 0)
    {
        raw ??= [];
        var e = new FileEdit { Changes = changes, Target = f.Path, Film = film is not null && Dvd.IsImage(f.Path) ? film.Number : 0 };
        if (f.OnlineOnly) { e.Blocked = "Online only; download it first"; return e; }
        if (f.Size == 0) { e.Blocked = "Empty file"; return e; }
        if (changes.Count + raw.Count == 0 && !alwaysUpgrade) return e;
        var home = film is null ? TagMap.HomeOf(f) : TagHome.NeedsUpgrade;
        // Old QuickTime movies with a compressed header cannot take tags until their streams are in a new MOV.
        var packed = home == TagHome.NeedsUpgrade && TagMap.HomeOf(f.Path) == TagHome.File ? "Its movie header is stored compressed, which no program can add tags to. " : "";
        if (film is not null && Path.GetPathRoot(f.Path) is { } drive && drive.Length <= 3 && new DriveInfo(drive).DriveType == DriveType.CDRom) { e.Blocked = "Nothing can be written to the disc; copy the DVD to a drive first"; return e; }
        if (home == TagHome.Nowhere) { e.Blocked = "This file type cannot hold tags"; return e; }
        var into = home switch { TagHome.Sidecar => "x.xmp", TagHome.NeedsUpgrade => o.UpgradeVideos ? "x.mp4" : "x.xmp", _ => f.Path };
        var lost = raw.Where(r => !TagMap.CanHold(into, r.Tag)).Select(r => r.Tag).ToList();
        var leftOut = lost.Count == 0 ? null : $"{string.Join(", ", lost)} cannot be stored in this type of file and is left out";
        raw = raw.Where(r => TagMap.CanHold(into, r.Tag)).ToList();
        if (changes.Count + raw.Count == 0 && !alwaysUpgrade) { e.WhyNot = leftOut; return e; }
        string? container = null;
        if (home == TagHome.NeedsUpgrade)
        {
            var c = alwaysUpgrade || o.UpgradeVideos ? Containers.Choose(f.Path, ct, e.Film) : null;
            if (c?.Extension is { } ext)
            {
                e.Step = StepKind.Upgrade;
                container = ext;
                e.Target = film is null ? FreeName(Path.ChangeExtension(f.Path, ext)) : FilmTarget(film, films, ext);
                e.Note = packed + c.Why + (c.LeftOut is null ? "" : $". Leaves out the {c.LeftOut}, which it cannot hold");
                // Everything already known about the video comes along.
                var set = changes.Select(x => x.Field).ToHashSet();
                foreach (var field in Enum.GetValues<TagField>().Where(x => !set.Contains(x)))
                {
                    if (field == TagField.Taken)
                    {
                        if (f.Info is { Taken: { } t } && HasOwnDate(f)) changes.Add(new(field, null, TagMap.DateText(t)) { Offset = Zones.Offset(o.Zone, t) });
                    }
                    else if ((now.Value(field) ?? (field == TagField.Make ? f.Info?.Make : field == TagField.Model ? f.Info?.CameraModel : null)) is { } v) changes.Add(new(field, null, v));
                }
            }
            else if (alwaysUpgrade) { e.Blocked = packed + c!.Why; return e; }
            else { home = TagHome.Sidecar; e.Note = packed + (c is null ? "Kept in a sidecar file, which many programs ignore" : c.Why + ", so a sidecar file is used, which many programs ignore"); }
        }
        if (home == TagHome.Sidecar)
        {
            e.Target = SidecarOf(f.Path);
            e.TargetAsPreviewed = Scanner.Describe(e.Target);
            e.Step = e.TargetAsPreviewed is not null ? StepKind.Edit : StepKind.NewSidecar;
            e.Note ??= "Kept in a sidecar file, so the original stays untouched";
        }
        // Where an upgrade turned out to be impossible, a sidecar holds less than the new video would have.
        raw = raw.Where(r => TagMap.CanHold(e.Target, r.Tag)).ToList();
        e.Raw = raw;
        if (leftOut is not null) e.Note = e.Note is null ? leftOut : $"{e.Note}. {leftOut}";
        if (changes.Count + raw.Count == 0 && !alwaysUpgrade) { e.WhyNot = "This tag cannot be stored for this file"; return e; }
        var args = TagMap.Args(e.Target, now, changes);
        args.AddRange(raw.SelectMany(TagMap.RawArgs));
        DateTime? time = null;
        if (o.MatchFileTimes)
        {
            var c = changes.FirstOrDefault(x => x.Field == TagField.Taken);
            if (c is not null && TagMap.ParseDate(c.New) is { } d) time = d - c.Offset!.Value;
            else if (f.Info is { Taken: { } t } && HasOwnDate(f)) time = t - Zones.Offset(o.Zone, t);
            if (time < new DateTime(1980, 1, 2)) { e.Note = (e.Note is null ? "" : e.Note + ". ") + "Some drives cannot store a Modified date this old"; }
            if (time is { } x1) time = DateTime.SpecifyKind(x1, DateTimeKind.Utc);
        }
        e.Payload = new(args.ToArray(), changes.ToDictionary(c => c.Field, c => c.New)) { Container = container, Film = e.Film, Parts = film is null || e.Film > 0 ? null : Dvd.Parts(f.Path).Select(x => Scanner.Describe(x)!).Select(x => new FilePart(x.Path, x.Size, x.ModifiedUtc)).ToArray(), FileTimeUtc = time, ExpectRaw = raw.Count == 0 ? null : raw.ToDictionary(r => r.Tag, r => r.New) };
        return e;
    }

    static string FreeName(string path)
    {
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var p = path;
        for (int n = 2; File.Exists(p); n++) p = $"{stem}_{n}{Path.GetExtension(path)}";
        return p;
    }

    OperationPlan EditPlan(string title, List<(FileRecord File, FileEdit Edit)> items, EditOptions o, FolderRules rules, List<string> notes)
    {
        // Two old videos with the same name but different types would become the same new file.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, e) in items.Where(i => i.Edit.Step == StepKind.Upgrade && i.Edit.Blocked is null))
            for (int n = 2; !used.Add(e.Target); n++) e.Target = Path.Combine(Path.GetDirectoryName(e.Target)!, $"{Path.GetFileNameWithoutExtension(e.Target)}_{n}{Path.GetExtension(e.Target)}");
        foreach (var g in items.Where(i => i.Edit.Note is not null && i.Edit.Blocked is null).GroupBy(i => i.Edit.Note)) notes.Add($"{g.Count()} file(s): {g.Key}.");
        if (items.Any(i => i.Edit.Step == StepKind.Upgrade)) notes.Add("New video files are created beside the originals, for a DVD beside its folder. Afterwards you compare them and decide which to keep.");
        var all = items.SelectMany(i => i.Edit.Changes.Select(c => (Old: c.Field == TagField.Taken && !HasOwnDate(i.File) ? null : c.Old, c.New)) /* a guessed date is not a value */.Concat(i.Edit.Raw.Select(r => (r.Old, r.New)))).ToList();
        var fill = all.Where(c => c.New is not null).ToList();
        if (fill.Count > 0) notes.Add($"{fill.Count(c => c.Old is null)} value(s) are filled in, {fill.Count(c => c.Old is not null)} replace an existing value.");
        int gone = all.Count(c => c.New is null && c.Old is not null);
        if (gone > 0) notes.Add($"{gone} value(s) are removed.");
        if (o.MatchFileTimes) notes.Add("Each file's Created and Modified dates are set to its date taken.");
        return new OperationPlan
        {
            Kind = OperationKind.Edit, Title = title, Verb = items.All(i => i.Edit.Step == StepKind.Upgrade) ? "Upgrade" : "Change", Rules = rules, Trash = trash, Notes = notes,
            Items = items.Select(i => new PlanItem { Source = i.File, RelatedKey = i.File.Path, Edit = i.Edit }).ToList()
        }.Recalculate();
    }
}
