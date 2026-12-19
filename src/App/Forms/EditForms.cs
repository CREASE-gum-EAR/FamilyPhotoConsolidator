using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>The forms for tags, dates and Takeout details. They only collect options; the dry run follows.</summary>
static class EditForms
{
    static TextBlock Label(string t) => new() { Text = t, Margin = new(0, 10, 0, 3), FontWeight = FontWeights.SemiBold };
    static TextBlock Quiet(string t) { var b = new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }; b.SetResourceReference(TextBlock.ForegroundProperty, "Quiet"); return b; }
    static TextBlock Problem() { var b = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) }; b.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); return b; }
    static RadioButton Radio(string text, string group, bool on = false) => new() { Content = text, GroupName = group, IsChecked = on, Margin = new(0, 3, 0, 0) };
    static ScrollViewer Scroll(UIElement e) => new() { Content = e, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    static void Name(UIElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);

    static string? Limits(List<FileRecord> files)
    {
        var never = files.Where(f => TagMap.HomeOf(f) == TagHome.Nowhere).ToList();
        var old = files.Where(f => TagMap.HomeOf(f) == TagHome.NeedsUpgrade).ToList();
        var parts = new List<string>();
        if (never.Count > 0) parts.Add($"{never.Count} of {files.Count} file(s) cannot hold tags and will be skipped ({Types(never)}).");
        if (old.Count > 0) parts.Add($"{old.Count} older video(s) cannot hold tags as they are ({Types(old)}). See the choice at the bottom.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
        static string Types(List<FileRecord> f) => string.Join(", ", f.Select(x => Path.GetExtension(x.Path).TrimStart('.').ToUpperInvariant()).Distinct());
    }

    /// <summary>How to deal with old video formats; null when there are none in the selection.</summary>
    static RadioButton? AddVideoChoice(Panel p, List<FileRecord> files)
    {
        if (!files.Any(f => TagMap.HomeOf(f) == TagHome.NeedsUpgrade)) return null;
        p.Children.Add(Label("Older videos (AVI, MTS, MKV, WMV, MPG, and old QuickTime MOV with a compressed header)"));
        var up = Radio("Make an MP4 or MOV copy that can hold tags, without re-encoding. You then check it and decide about the original.", "video", true);
        p.Children.Add(up);
        p.Children.Add(Radio("Keep the file and write a sidecar (.xmp), which many programs ignore", "video"));
        return up;
    }

    public static void Tags(OverlayWindow o, List<FileRecord> files, Dictionary<string, TagState> states, List<string> known, Action<EditOptions> go)
    {
        var p = new StackPanel();
        p.Children.Add(Quiet($"{files.Count} file(s). Only what you change here is written; everything else stays as it is."));
        if (Limits(files) is { } limit) p.Children.Add(MainWindow.Text("⚠ " + limit));

        var grid = new Grid { Margin = new(0, 8, 0, 0) };
        foreach (var w in new[] { new GridLength(110), new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(190) }) grid.ColumnDefinitions.Add(new() { Width = w });
        void Cell(UIElement e, int column) { Grid.SetRow(e, grid.RowDefinitions.Count - 1); Grid.SetColumn(e, column); grid.Children.Add(e); }
        var values = new Dictionary<TagField, Func<string?>>();

        (string? Same, string Hint) Now(TagField f)
        {
            var all = files.Select(x => states[x.Path].Value(f)).ToList();
            int with = all.Count(v => v is not null);
            return with == 0 ? (null, "empty") : all.Distinct().Count() == 1 ? (all[0], "") : (null, $"multiple values ({with} of {all.Count} have one)");
        }

        foreach (var (field, title, lines) in new[] { (TagField.Title, "Title", 1), (TagField.Caption, "Caption", 3), (TagField.Artist, "Artist", 1), (TagField.Copyright, "Copyright", 1), (TagField.Make, "Camera make", 1), (TagField.Model, "Camera model", 1) })
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var (same, hint) = Now(field);
            var box = new TextBox { Text = same ?? "", Margin = new(0, 3, 8, 3), AcceptsReturn = lines > 1, TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap, MinLines = lines };
            Name(box, title);
            var remove = new CheckBox { Content = "Remove", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 10, 0), IsEnabled = same is not null || hint != "empty" };
            Name(remove, "Remove " + title);
            remove.Checked += (_, _) => box.IsEnabled = false;
            remove.Unchecked += (_, _) => box.IsEnabled = true;
            var start = box.Text;
            values[field] = () => remove.IsChecked == true ? "" : box.Text != start ? box.Text : null;
            Cell(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center }, 0); Cell(box, 1); Cell(remove, 2); Cell(Quiet(hint), 3);
        }

        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var rating = new ComboBox { ItemsSource = new[] { "Leave as it is", "★", "★★", "★★★", "★★★★", "★★★★★", "Remove" }, SelectedIndex = 0, Width = 160, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 3, 0, 3) };
        Name(rating, "Rating");
        var stars = Now(TagField.Rating);
        Cell(new TextBlock { Text = "Rating", VerticalAlignment = VerticalAlignment.Center }, 0); Cell(rating, 1); Cell(Quiet(stars.Same is { } s ? $"now {s} of 5" : stars.Hint), 3);
        p.Children.Add(grid);

        p.Children.Add(Label("Add keywords"));
        var row = new DockPanel();
        var suggest = new ComboBox { Width = 220, ItemsSource = known, Text = "", IsEnabled = known.Count > 0, Margin = new(8, 0, 0, 0), ToolTip = "Keywords already in use. Choosing one adds it." };
        Name(suggest, "Keywords already in use");
        DockPanel.SetDock(suggest, Dock.Right);
        var add = new TextBox();
        Name(add, "Keywords to add");
        suggest.SelectionChanged += (_, _) =>
        {
            if (suggest.SelectedItem is not string k) return;
            add.Text = string.Join("; ", TagMap.SplitKeywords(add.Text).Append(k).Distinct(StringComparer.OrdinalIgnoreCase));
            suggest.SelectedItem = null;
        };
        row.Children.Add(suggest); row.Children.Add(add);
        p.Children.Add(row);
        p.Children.Add(Quiet("Separate several with ; or ,"));

        var present = files.SelectMany(f => states[f.Path].Keywords).GroupBy(k => k, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        var removals = new List<CheckBox>();
        if (present.Count > 0)
        {
            p.Children.Add(Label("Remove keywords"));
            var wrap = new WrapPanel();
            foreach (var g in present) { var c = new CheckBox { Content = new TextBlock { Text = $"{g.Key} ({g.Count()})" }, Tag = g.Key, Margin = new(0, 2, 16, 2) }; Name(c, "Remove keyword " + g.Key); removals.Add(c); wrap.Children.Add(c); }
            p.Children.Add(wrap);
        }

        int located = files.Count(f => states[f.Path].Gps is not null);
        p.Children.Add(Label("Location"));
        var gps = new CheckBox { Content = $"Remove the location (GPS) from {located} file(s)", IsEnabled = located > 0 };
        p.Children.Add(gps);

        p.Children.Add(Label("Files that already have a value in a field you filled in"));
        p.Children.Add(Radio("Keep their value; fill in only the empty ones", "exist", true));
        var replace = Radio("Replace it", "exist");
        p.Children.Add(replace);
        var up = AddVideoChoice(p, files);

        var first = states[files[0].Path];
        var all = new ListView { MaxHeight = 260, ItemsSource = first.Everything };
        var view = new GridView();
        view.Columns.Add(new GridViewColumn { Header = "Tag", Width = 260, DisplayMemberBinding = new System.Windows.Data.Binding("Key") });
        view.Columns.Add(new GridViewColumn { Header = "Value", Width = 460, DisplayMemberBinding = new System.Windows.Data.Binding("Value") });
        all.View = view;
        var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var (tag, value) = (new TextBox { Width = 260 }, new TextBox());
        Name(tag, "Tag name"); Name(value, "New value for the tag");
        var why = Quiet("Choose a tag from the list, or type its name, such as XMP-dc:Source.");
        why.Margin = new(0, 4, 0, 4);
        var pending = new StackPanel();
        Button set = null!, drop = null!;
        void Check()
        {
            var t = tag.Text.Trim();
            var now = first.Raw(t);
            var no = t.Length == 0 ? "" : TagMap.RawProblem(t, now);
            why.Text = t.Length == 0 ? "Choose a tag from the list, or type its name, such as XMP-dc:Source." : no ?? (files.Count(f => states[f.Path].Raw(t) is not null) is var n && n > 0 ? $"{n} of {files.Count} file(s) have this tag.{(replace.IsChecked == true ? "" : " To change those, choose \"Replace it\" above.")}" : "None of the selected files has this tag yet.");
            set.IsEnabled = no is null && value.Text.Trim().Length > 0;
            drop.IsEnabled = no is null;
        }
        void List()
        {
            pending.Children.Clear();
            foreach (var (t, v) in raw)
            {
                var undo = OverlayWindow.Button("Forget this", () => { raw.Remove(t); List(); });
                Name(undo, "Forget the change to " + t);
                var line = new DockPanel { Margin = new(0, 2, 0, 2) };
                DockPanel.SetDock(undo, Dock.Right);
                line.Children.Add(undo);
                line.Children.Add(new TextBlock { Text = v.Length == 0 ? $"{t}: remove" : $"{t}: {v}", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                pending.Children.Add(line);
            }
        }
        set = OverlayWindow.Button("Set", () => { raw[tag.Text.Trim()] = value.Text.Trim(); List(); }, enabled: false);
        drop = OverlayWindow.Button("Remove", () => { raw[tag.Text.Trim()] = ""; List(); }, enabled: false);
        set.ToolTip = drop.ToolTip = "Adds this to the changes; nothing is written before the dry run";
        Name(drop, "Remove this tag");
        tag.TextChanged += (_, _) => Check();
        value.TextChanged += (_, _) => Check();
        replace.Checked += (_, _) => Check();
        replace.Unchecked += (_, _) => Check();
        all.SelectionChanged += (_, _) => { if (all.SelectedItem is KeyValuePair<string, string> k) (value.Text, tag.Text) = (k.Value, k.Key); };
        var entry = new Grid { Margin = new(0, 6, 0, 0) };
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) entry.ColumnDefinitions.Add(new() { Width = w });
        foreach (var (x, n) in new UIElement[] { tag, value, set, drop }.Select((x, n) => (x, n))) { Grid.SetColumn(x, n); entry.Children.Add(x); }
        value.Margin = new(6, 0, 6, 0);
        p.Children.Add(new Expander { Header = "Advanced: all tags", Margin = new(0, 12, 0, 0), Content = new StackPanel { Children = { Quiet($"Tags in {files[0].Name}. A change here applies to all {files.Count} selected file(s)."), all, entry, why, pending } } });

        var problem = Problem();
        p.Children.Add(problem);
        o.Present("Edit tags", Scroll(p), null, OverlayWindow.Button("Cancel", o.Finish), OverlayWindow.Button("Preview", () =>
        {
            var v = values.Select(x => (x.Key, Value: x.Value())).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!);
            if (rating.SelectedIndex > 0) v[TagField.Rating] = rating.SelectedIndex == 6 ? "" : rating.SelectedIndex.ToString(CultureInfo.InvariantCulture);
            if (gps.IsChecked == true) v[TagField.Gps] = "";
            var options = new EditOptions
            {
                Values = v, AddKeywords = TagMap.SplitKeywords(add.Text), RemoveKeywords = removals.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray(),
                ReplaceExisting = replace.IsChecked == true, UpgradeVideos = up?.IsChecked != false, Raw = new(raw)
            };
            if (raw.Count + v.Count + options.AddKeywords.Length + options.RemoveKeywords.Length == 0) { problem.Text = "Change something first."; return; }
            o.Finish();
            go(options);
        }, true));
    }

    static readonly (DateMode Mode, string Text, string Help)[] Modes =
    [
        (DateMode.Set, "Set date and time", "All selected files get this date and time."),
        (DateMode.SetDateOnly, "Set the date, keep each file's time", "Files without a known time get 12:00."),
        (DateMode.ApproximateMonth, "Only the month and year are known", "Stored as the 1st of the month, with the keyword \"approximate date: month\"."),
        (DateMode.ApproximateYear, "Only the year is known", "Stored as 1 July, with the keyword \"approximate date: year\"."),
        (DateMode.Shift, "Shift: the camera's clock was wrong", "Adds or subtracts the same amount everywhere. Files without a reliable date are left alone."),
        (DateMode.Sequence, "Sequence: keep scans in order", "The first file gets this date and time, each next one a little later. Files are taken by current date, then by name."),
        (DateMode.FileModified, "Use the file's Modified or Created time", "Each file gets its own Modified or Created time from Windows, as clock time in the time zone below."),
        (DateMode.FromFile, "Take it from the file or folder name", "You first confirm how the names are to be read. Names you leave unconfirmed are not used."),
        (DateMode.LabelZone, "Correct the time zone, clock time stays", "For photos with the right clock time but no time zone, or a wrong one."),
        (DateMode.ConvertZone, "Convert to another time zone, clock time changes", "For a camera that was still set to the time at home."),
        (DateMode.VideoClockWasLocal, "Videos only: the camera stored local time", "For videos that are off from photos of the same event by whole hours. Their time is stored as UTC by standard, but some cameras write local time instead.")
    ];

    static ComboBox Zones(string id) { var all = TimeZoneInfo.GetSystemTimeZones(); return new() { ItemsSource = all, DisplayMemberPath = "DisplayName", SelectedItem = all.FirstOrDefault(z => z.Id == id) ?? all.FirstOrDefault(z => z.Id == TimeZoneInfo.Local.Id), Width = 420, HorizontalAlignment = HorizontalAlignment.Left }; }

    public static ComboBox ZoneBox(AppState s) { var b = Zones(s.TimeZone); Name(b, "Time zone"); b.SelectionChanged += (_, _) => { if (b.SelectedItem is TimeZoneInfo z) s.TimeZone = z.Id; }; return b; }

    /// <summary>The user wants to be asked this every time, so nothing is preselected.</summary>
    static (RadioButton Keep, RadioButton Match) AddFileTimes(Panel p)
    {
        p.Children.Add(Label("Each file's Modified and Created dates in Windows"));
        var (keep, match) = (Radio("Leave as they are", "times"), Radio("Change them to the new date taken", "times"));
        p.Children.Add(keep); p.Children.Add(match);
        return (keep, match);
    }

    const int MostGroups = 30;

    /// <summary>Shows how the names could be read, with examples. Nothing is preselected: the user confirms each kind of name.</summary>
    static (UIElement View, Func<(Dictionary<string, NameReading> Names, bool ElseFolder, string? Problem)> Read) NameForm(List<FileRecord> files)
    {
        var p = new StackPanel();
        var rows = new List<Func<(List<FileRecord> Files, NameReading? Reading, string? Problem)>>();
        var groups = NameDates.Groups(files);
        foreach (var g in groups.Take(MostGroups))
        {
            p.Children.Add(Label($"{g.Files.Count:N0} name(s) like {g.Files[0].Name}"));
            if (g.Readings.Count == 0) p.Children.Add(Quiet("Nothing here looks like a date."));
            var items = new List<string> { g.Readings.Count > 0 ? "(choose how to read these names)" : "Do not use these names" };
            items.AddRange(g.Readings.Select(r => $"{Sentence(NamePattern.Parse(r.Pattern).Pattern!.Words)}  →  {Example(g.Files, new(r.Pattern))}"));
            if (g.Readings.Count > 0) items.Add("Do not use these names");
            items.Add("Another pattern...");
            int custom = items.Count - 1;
            bool Used(int i) => i == custom || i >= 1 && i <= g.Readings.Count;
            var pick = new ComboBox { ItemsSource = items, SelectedIndex = 0 };
            Name(pick, "How to read names like " + g.Files[0].Name);
            var pattern = new TextBox { Margin = new(0, 4, 0, 0) };
            Name(pattern, "Pattern for names like " + g.Files[0].Name);
            var rules = Quiet("{YYYY} or {YY} year, {MM} month, {MMM} month name, {DD} day, {hh} hour, {mm} minute, {ss} second, {tt} AM/PM. {M} {D} {h} also accept one digit. * is any text and # any number. Capitals matter: {MM} is the month, {mm} the minute.");
            var year = new TextBox { Width = 70, Margin = new(0, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center };
            Name(year, "Year for names like " + g.Files[0].Name);
            int inFolder = g.Files.Count(x => NameDates.FolderYear(x.Folder) is not null);
            var folder = new CheckBox { Content = $"Use the year in the folder name ({inFolder:N0} of {g.Files.Count:N0} have one)", IsEnabled = inFolder > 0, VerticalAlignment = VerticalAlignment.Center };
            var yearLine = new WrapPanel { Margin = new(0, 4, 0, 0), Children = { new TextBlock { Text = "These names have no year. Year:", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) }, year, folder } };
            var shown = MainWindow.Text("");
            shown.Margin = new(0, 4, 0, 0);
            foreach (var x in new UIElement[] { pick, pattern, rules, yearLine, shown }) p.Children.Add(x);

            (NameReading? Reading, string? Problem) Now()
            {
                if (!Used(pick.SelectedIndex)) return (null, null);
                var (parsed, wrong) = NamePattern.Parse(pattern.Text);
                if (parsed is null) return (null, wrong);
                int? y = null;
                if (parsed.NeedsYear && year.Text.Trim().Length > 0)
                {
                    if (!int.TryParse(year.Text, out var n) || n < 1840 || n > DateTime.Today.Year) return (null, $"Enter a year between 1840 and {DateTime.Today.Year}.");
                    y = n;
                }
                if (parsed.NeedsYear && y is null && folder.IsChecked != true) return (null, "Enter the year, since the names do not have one.");
                return (new(pattern.Text.Trim(), y, parsed.NeedsYear && folder.IsChecked == true), null);
            }
            void Show()
            {
                int i = pick.SelectedIndex;
                Visibility When(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
                pattern.Visibility = rules.Visibility = When(i == custom);
                yearLine.Visibility = When(Used(i) && NamePattern.Parse(pattern.Text).Pattern?.NeedsYear == true);
                shown.Visibility = When(Used(i));
                if (!Used(i)) return;
                var (r, wrong) = Now();
                if (r is null) { shown.Text = wrong; return; }
                var fits = g.Files.Where(x => NameDates.Resolve(x, r) is not null).ToList();
                var not = g.Files.Except(fits).ToList();
                // The first, the last and two between show whether the reading holds throughout.
                var some = fits.Count == 0 ? [] : new[] { 0, fits.Count / 3, fits.Count * 2 / 3, fits.Count - 1 }.Distinct().Select(n => fits[n]);
                shown.Text = string.Join("\n", some.Select(x => $"{x.Name}  →  {Example([x], r)}")
                    .Append(not.Count == 0 ? (fits.Count == 1 ? "The name can be read this way." : $"All {fits.Count:N0} names can be read this way.") : $"{fits.Count:N0} can be read this way. {not.Count:N0} cannot and are left alone: {string.Join(", ", not.Take(3).Select(x => x.Name))}{(not.Count > 3 ? " and others" : "")}"));
            }
            pick.SelectionChanged += (_, _) =>
            {
                int i = pick.SelectedIndex;
                if (i >= 1 && i <= g.Readings.Count) pattern.Text = g.Readings[i - 1].Pattern;
                else if (i == custom && pattern.Text.Length == 0) pattern.Text = g.Readings.Count > 0 ? g.Readings[0].Pattern : "*{YYYY}{MM}{DD}*";
                Show();
            };
            pattern.TextChanged += (_, _) => Show();
            year.TextChanged += (_, _) => Show();
            folder.Checked += (_, _) => Show();
            folder.Unchecked += (_, _) => Show();
            Show();
            rows.Add(() => { var (r, wrong) = Now(); return (g.Files, r, r is not null && !g.Files.Any(x => NameDates.Resolve(x, r) is not null) ? "None of the names fits the pattern." : wrong); });
        }
        if (groups.Count > MostGroups) p.Children.Add(MainWindow.Text($"⚠ The names are written in {groups.Count} different ways. Only the first {MostGroups} are listed; select fewer files to see the others."));
        int other = files.Count(x => Planner.NotInName(x) is not null);
        var rest = new CheckBox { Content = $"Where the name gives no date, use the Google Takeout file or a full date in the folder name ({other:N0} file(s) have one)", IsEnabled = other > 0, Margin = new(0, 12, 0, 0) };
        p.Children.Add(rest);
        return (p, () =>
        {
            var names = new Dictionary<string, NameReading>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var (of, r, wrong) = row();
                if (wrong is not null) return (names, false, $"Names like {of[0].Name}: {wrong}");
                if (r is not null) foreach (var x in of) names[x.Path] = r;
            }
            return (names, rest.IsChecked == true, names.Count == 0 && rest.IsChecked != true ? "Choose how to read at least one kind of name." : null);
        });

        static string Sentence(string s) => char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];
        static string Example(List<FileRecord> of, NameReading r)
        {
            foreach (var x in of)
            {
                if (NamePattern.Parse(r.Pattern).Pattern is { NeedsYear: true } && r.Year is null && !r.YearFromFolder)
                {
                    if (NamePattern.Parse(r.Pattern).Pattern!.Read(NameDates.Stem(x)) is { } d) return $"{new DateTime(2000, d.Month!.Value, d.Day!.Value):M}, no year{(d.Time is { } c ? $", {DateTime.Today + c:T}" : "")}";
                }
                else if (NameDates.Resolve(x, r) is { } v)
                    return v.Mark.EndsWith("year", StringComparison.Ordinal) ? $"{v.Local.Year} (approx.)" : v.Mark.Length > 0 ? $"{v.Local:Y} (approx.)" : $"{v.Local:D}, " + (v.TimeFromName ? $"{v.Local:T}" : $"{v.Local:T} (no time in the name)");
            }
            return "does not fit";
        }
    }

    public static void Date(OverlayWindow o, List<FileRecord> files, AppState state, Action<EditOptions> go)
    {
        var first = files.OrderBy(f => f.Info?.Taken ?? DateTime.MaxValue).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).First();
        var start = first.Info is { Taken: { } t, LowConfidenceDate: false } ? t : DateTime.Today.AddHours(12);
        var p = new StackPanel();
        if (Limits(files) is { } limit) p.Children.Add(MainWindow.Text("⚠ " + limit));
        p.Children.Add(Label($"What to do with the date taken of {files.Count} file(s)"));
        var mode = new ComboBox { ItemsSource = Modes.Select(m => m.Text).ToList(), SelectedIndex = 0, Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
        Name(mode, "What to do with the date");
        var help = Quiet("");
        help.Margin = new(0, 4, 0, 0);
        p.Children.Add(mode); p.Children.Add(help);

        static TextBox Box(string text, string name, double width) { var b = new TextBox { Text = text, Width = width, Margin = new(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center }; Name(b, name); return b; }
        static StackPanel Line(params UIElement[] e) { var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 3, 0, 3) }; foreach (var x in e) s.Children.Add(x); return s; }
        static TextBlock Word(string t) => new() { Text = t, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
        var date = new DatePicker { SelectedDate = start.Date, Width = 150, Margin = new(0, 0, 8, 0) };
        Name(date, "Date");
        var time = Box(start.ToString("T"), "Time", 110);
        var year = Box(start.Year.ToString(CultureInfo.CurrentCulture), "Year", 70);
        var month = new ComboBox { ItemsSource = CultureInfo.CurrentCulture.DateTimeFormat.MonthNames.Take(12).ToList(), SelectedIndex = start.Month - 1, Width = 130, Margin = new(0, 0, 8, 0) };
        Name(month, "Month");
        var (dateLine, timeLine) = (Line(Word("Date"), date), Line(Word("Time"), time));
        var (monthLine, yearLine) = (Line(Word("Month"), month), Line(Word("Year"), year));
        var step = Box("60", "Seconds between files", 70);
        var stepLine = Line(Word("Seconds between files"), step);

        var sign = new ComboBox { ItemsSource = new[] { "Add (the clock was behind)", "Subtract (the clock was ahead)" }, SelectedIndex = 0, Width = 210, Margin = new(0, 0, 8, 0) };
        Name(sign, "Add or subtract");
        var (days, hours, minutes, seconds) = (Box("0", "Days", 55), Box("0", "Hours", 45), Box("0", "Minutes", 45), Box("0", "Seconds", 45));
        var realDate = new DatePicker { SelectedDate = start.Date, Width = 150, Margin = new(0, 0, 8, 0) };
        Name(realDate, "Correct date");
        var realTime = Box(start.ToString("T"), "Correct time", 110);
        var problem = Problem();
        var work = OverlayWindow.Button("Calculate", () =>
        {
            if (Read(realDate, realTime) is not { } real) { problem.Text = "Enter the correct date and time."; return; }
            var d = real - new DateTime(start.Ticks - start.Ticks % TimeSpan.TicksPerSecond);
            sign.SelectedIndex = d < TimeSpan.Zero ? 1 : 0;
            d = d.Duration();
            (days.Text, hours.Text, minutes.Text, seconds.Text, problem.Text) = (d.Days.ToString(), d.Hours.ToString(), d.Minutes.ToString(), d.Seconds.ToString(), "");
        }, enabled: first.Info is { Taken: not null, LowConfidenceDate: false });
        var shiftLine = new StackPanel { Children = { Line(sign), Line(days, Word("days"), hours, Word("h"), minutes, Word("min"), seconds, Word("s")), Quiet($"Or give the correct time for {first.Name}, now dated {start:g}:"), Line(realDate, realTime, work) } };

        var (zone, from) = (Zones(state.TimeZone), Zones(state.TimeZone));
        Name(zone, "Time zone"); Name(from, "Time zone the camera was set to");
        var fromLine = new StackPanel { Children = { Label("The camera was set to"), from } };
        var zoneTitle = Label("");
        var zoneLine = new StackPanel { Children = { zoneTitle, zone } };
        var (useModified, useCreated) = (Radio("Modified", "filetime"), Radio("Created", "filetime"));
        var times = Quiet($"For example {first.Name}: Modified {first.ModifiedUtc.ToLocalTime():g}, Created {first.CreatedUtc.ToLocalTime():g}. A copied file often has the day it was copied as its Created time.");
        var fileTimeLine = new StackPanel { Children = { Label("Which time to use"), useModified, useCreated, times } };
        var names = new ContentControl { Focusable = false };
        Func<(Dictionary<string, NameReading> Names, bool ElseFolder, string? Problem)>? readNames = null;
        p.Children.Add(names);
        foreach (var x in new UIElement[] { fileTimeLine, dateLine, monthLine, yearLine, timeLine, stepLine, shiftLine, fromLine, zoneLine }) p.Children.Add(x);

        var also = new CheckBox { Content = "Also change files that already have a date taken", IsChecked = true, Margin = new(0, 12, 0, 0) };
        p.Children.Add(also);
        var (keep, match) = AddFileTimes(p);
        var up = AddVideoChoice(p, files);
        p.Children.Add(problem);

        DateMode Mode() => Modes[Math.Max(0, mode.SelectedIndex)].Mode;
        void Show()
        {
            var m = Mode();
            help.Text = Modes[mode.SelectedIndex].Help;
            void On(UIElement e, bool yes) => e.Visibility = yes ? Visibility.Visible : Visibility.Collapsed;
            if (m is DateMode.FromFile && readNames is null) (names.Content, readNames) = NameForm(files);
            On(names, m is DateMode.FromFile);
            On(fileTimeLine, m is DateMode.FileModified);
            On(dateLine, m is DateMode.Set or DateMode.SetDateOnly or DateMode.Sequence);
            On(timeLine, m is DateMode.Set or DateMode.Sequence);
            On(monthLine, m is DateMode.ApproximateMonth);
            On(yearLine, m is DateMode.ApproximateMonth or DateMode.ApproximateYear);
            On(stepLine, m is DateMode.Sequence);
            On(shiftLine, m is DateMode.Shift);
            On(fromLine, m is DateMode.ConvertZone);
            zoneTitle.Text = m is DateMode.ConvertZone ? "Change it to the time in" : "Time zone where the files were taken";
            bool usesOld = m is DateMode.Shift or DateMode.LabelZone or DateMode.ConvertZone or DateMode.VideoClockWasLocal;
            also.IsEnabled = !usesOld; // these only make sense for files that have a date
            also.IsChecked = m is not (DateMode.FromFile or DateMode.FileModified);
            problem.Text = "";
        }
        mode.SelectionChanged += (_, _) => Show();
        Show();

        o.Present("Set date taken", Scroll(p), null, OverlayWindow.Button("Cancel", o.Finish), OverlayWindow.Button("Preview", () =>
        {
            var m = Mode();
            DateTime when = default;
            TimeSpan amount = default;
            if (m is DateMode.Set or DateMode.Sequence) { if (Read(date, time) is not { } w) { problem.Text = "Enter a valid date and time, such as 14:30:00."; return; } when = w; }
            if (m is DateMode.SetDateOnly) { if (date.SelectedDate is not { } w) { problem.Text = "Enter a valid date."; return; } when = w; }
            if (m is DateMode.ApproximateYear or DateMode.ApproximateMonth)
            {
                if (!int.TryParse(year.Text, out var y) || y < 1840 || y > DateTime.Today.Year) { problem.Text = $"Enter a year between 1840 and {DateTime.Today.Year}."; return; }
                when = new(y, month.SelectedIndex + 1, 1);
            }
            if (when > DateTime.Now.AddDays(1)) { problem.Text = "That date is in the future."; return; }
            if (m is DateMode.Sequence) { if (!double.TryParse(step.Text, out var x) || x < 0 || x > 1e7) { problem.Text = "Enter the number of seconds between files."; return; } amount = TimeSpan.FromSeconds(x); }
            if (m is DateMode.Shift)
            {
                var n = new[] { days, hours, minutes, seconds }.Select(b => int.TryParse(b.Text, out var i) && i is >= 0 and < 100000 ? i : -1).ToArray();
                amount = n.Min() < 0 ? TimeSpan.Zero : new TimeSpan(n[0], n[1], n[2], n[3]);
                if (amount == TimeSpan.Zero) { problem.Text = "Enter how much to shift, in whole numbers."; return; }
                if (sign.SelectedIndex == 1) amount = -amount;
            }
            var (read, elseFolder, wrong) = m is DateMode.FromFile ? readNames!() : ([], false, null);
            if (wrong is not null) { problem.Text = wrong; return; }
            if (m is DateMode.FileModified)
            {
                if (useModified.IsChecked != true && useCreated.IsChecked != true) { problem.Text = "Choose whether to use the Modified or the Created time."; return; }
                if (useCreated.IsChecked == true) m = DateMode.FileCreated;
            }
            if (keep.IsChecked != true && match.IsChecked != true) { problem.Text = "Choose what happens to the files' Modified and Created dates."; return; }
            o.Finish();
            go(new() { Names = read, ElseFolder = elseFolder, Date = m, When = when, Amount = amount, Zone = (TimeZoneInfo)zone.SelectedItem, FromZone = (TimeZoneInfo)from.SelectedItem, ReplaceExisting = also.IsChecked == true, MatchFileTimes = match.IsChecked == true, UpgradeVideos = up?.IsChecked != false });
        }, true));

        static DateTime? Read(DatePicker d, TextBox t) => d.SelectedDate is { } day && TimeOnly.TryParse(t.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var x) ? day.Date + new TimeSpan(x.Hour, x.Minute, x.Second) : null;
    }

    /// <summary>A DVD can hold extras or several shows; the user ticks the ones to keep as their own file.</summary>
    public static void Films(OverlayWindow o, List<(Dvd.Film Film, double? Seconds)> films, Action<IReadOnlyCollection<Dvd.Film>> go)
    {
        var p = new StackPanel { Children = { MainWindow.Text("Each film you tick becomes one new video file, without re-encoding. Menus are not carried over.") } };
        var boxes = new List<(CheckBox Box, Dvd.Film Film)>();
        foreach (var dvd in films.GroupBy(f => f.Film.Dvd, StringComparer.OrdinalIgnoreCase))
        {
            p.Children.Add(Label(System.IO.Path.GetFileName(dvd.Key.TrimEnd('\\')) is { Length: > 0 } n ? n : dvd.Key));
            foreach (var (film, seconds) in dvd)
            {
                var box = new CheckBox { Content = $"Film {film.Number}: {(seconds is { } s ? TimeSpan.FromSeconds(Math.Round(s)).ToString(@"h\:mm\:ss") : "unknown length")}, {film.Size / 1e6:N0} MB", Margin = new(0, 3, 0, 3) };
                boxes.Add((box, film));
                p.Children.Add(box);
            }
        }
        var problem = Problem();
        p.Children.Add(problem);
        o.Present("Films on the DVD", Scroll(p), null, OverlayWindow.Button("Cancel", o.Finish), OverlayWindow.Button("Preview", () =>
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Film).ToList();
            if (chosen.Count == 0) { problem.Text = "Tick at least one film."; return; }
            o.Finish();
            go(chosen);
        }, true));
    }

    public static void Takeout(OverlayWindow o, int selected, string target, AppState state, Action<bool, FavoriteAs, TimeZoneInfo, bool> go)
    {
        var p = new StackPanel { Children = { MainWindow.Text($"Reads the Google .json files beside the {selected} selected item(s) and writes their dates, locations and descriptions into the matching photos in:\n\n{target}\n\nOnly confirmed matches are used.") } };
        p.Children.Add(Label("Photos that already have a date, location or description"));
        p.Children.Add(Radio("Keep what they have; fill in only what is missing", "exist", true));
        var replace = Radio("Replace it with Google's", "exist");
        p.Children.Add(replace);
        p.Children.Add(Label("Photos marked as a favorite in Google"));
        var (key, five, none) = (Radio("Add the keyword \"Google favorite\"", "fav"), Radio("Give them 5 stars", "fav"), Radio("Do not carry this over", "fav"));
        p.Children.Add(key); p.Children.Add(five); p.Children.Add(none);
        p.Children.Add(Label("Time zone for the dates (Google stores UTC)"));
        var zone = Zones(state.TimeZone);
        Name(zone, "Time zone");
        p.Children.Add(zone);
        var (keep, match) = AddFileTimes(p);
        var problem = Problem();
        p.Children.Add(problem);
        o.Present("Import Takeout details", Scroll(p), null, OverlayWindow.Button("Cancel", o.Finish), OverlayWindow.Button("Preview", () =>
        {
            if (new[] { key, five, none }.All(r => r.IsChecked != true)) { problem.Text = "Choose what to do with favorites."; return; }
            if (keep.IsChecked != true && match.IsChecked != true) { problem.Text = "Choose what happens to the files' Modified and Created dates."; return; }
            o.Finish();
            go(replace.IsChecked == true, key.IsChecked == true ? FavoriteAs.Keyword : five.IsChecked == true ? FavoriteAs.FiveStars : FavoriteAs.Nothing, (TimeZoneInfo)zone.SelectedItem, match.IsChecked == true);
        }, true));
    }
}
