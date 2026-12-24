using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>Small option forms shown in the overlay.</summary>
static class Forms
{
    static readonly (SortKey Key, string Text)[] SortKeys =
    [
        (SortKey.Year, "Year taken"), (SortKey.Month, "Month taken"), (SortKey.Day, "Day taken"), (SortKey.TimeBlock, "Time of day"), (SortKey.Camera, "Camera"), (SortKey.Lens, "Lens"),
        (SortKey.Type, "Photos, RAW or videos"), (SortKey.Format, "File format"), (SortKey.Orientation, "Landscape or portrait"), (SortKey.Resolution, "Resolution"), (SortKey.Duration, "Video length"),
        (SortKey.FrameRate, "Video frame rate"), (SortKey.OriginalFolder, "Current folder name"), (SortKey.SourceDrive, "Drive"), (SortKey.Rating, "Rating"), (SortKey.Keyword, "First keyword"),
        (SortKey.Country, "Country"), (SortKey.State, "State or region"), (SortKey.City, "City or town")
    ];

    static TextBlock Label(string t) => new() { Text = t, Margin = new(0, 8, 0, 3), FontWeight = FontWeights.SemiBold };

    /// <summary>Choose, save and delete named settings. They only fill in the form.</summary>
    static UIElement Presets<T>(List<T> list, Func<T, string> nameOf, Action<T> apply, Func<string, T> make, Action save) where T : class
    {
        var pick = new ComboBox { Width = 200, Margin = new(0, 0, 6, 0) };
        var name = new TextBox { Width = 170, Margin = new(0, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(pick, "Saved presets");
        System.Windows.Automation.AutomationProperties.SetName(name, "Name for this preset");
        bool filling = false;
        Button delete = null!;
        void Fill(string? chosen)
        {
            filling = true;
            pick.ItemsSource = list.Select(nameOf).Order(StringComparer.CurrentCultureIgnoreCase).Prepend(list.Count == 0 ? "(none saved)" : "(choose one)").ToList();
            pick.SelectedItem = chosen;
            if (pick.SelectedIndex < 0) pick.SelectedIndex = 0;
            pick.IsEnabled = list.Count > 0;
            delete.IsEnabled = pick.SelectedIndex > 0;
            filling = false;
        }
        var store = OverlayWindow.Button("Save", () =>
        {
            var n = name.Text.Trim();
            list.RemoveAll(x => nameOf(x).Equals(n, StringComparison.CurrentCultureIgnoreCase));
            list.Add(make(n));
            save();
            Fill(n);
        }, enabled: false);
        delete = OverlayWindow.Button("Delete preset", () => { list.RemoveAll(x => nameOf(x) == (string)pick.SelectedItem); save(); Fill(null); });
        name.TextChanged += (_, _) => store.IsEnabled = name.Text.Trim().Length > 0;
        pick.SelectionChanged += (_, _) =>
        {
            if (filling || pick.SelectedItem is not string s || list.FirstOrDefault(x => nameOf(x) == s) is not { } p) { if (!filling) delete.IsEnabled = false; return; }
            delete.IsEnabled = true;
            name.Text = s;
            apply(p);
        };
        Fill(null);
        var row = new WrapPanel { Margin = new(0, 4, 0, 4) };
        foreach (var x in new UIElement[] { new TextBlock { Text = "Preset", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) }, pick, delete, new TextBlock { Text = "Save these settings as", VerticalAlignment = VerticalAlignment.Center, Margin = new(16, 0, 6, 0) }, name, store }) row.Children.Add(x);
        return row;
    }

    public static void Sort(OverlayWindow o, AppState state, StateStore store, string? other, Action<SortOptions, string?, bool> go)
    {
        var boxes = new List<ComboBox>();
        var p = new StackPanel { Children = { MainWindow.Text("Photos without the chosen property go into a clearly named folder such as \"No date\". Nothing is guessed. If the date is only in the file name, use Date > Take it from the file or folder name first.") } };
        for (int i = 0; i < 3; i++)
        {
            var c = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
            if (i > 0) c.Items.Add("(nothing more)");
            foreach (var k in SortKeys) c.Items.Add(k.Text);
            var saved = i < state.SortLevels.Count ? SortKeys.FirstOrDefault(k => k.Key.ToString() == state.SortLevels[i]).Text : null;
            c.SelectedItem = saved ?? c.Items[0];
            boxes.Add(c);
            p.Children.Add(Label(i == 0 ? "Sort by" : "Then by"));
            p.Children.Add(c);
        }
        p.Children.Add(Label("Month folders look like"));
        var month = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = new[] { "yyyy-MM", "MM", "MMMM", "MM MMMM", "yyyy MMMM" }, SelectedIndex = 0 };
        var example = new TextBlock { Margin = new(0, 2, 0, 0) };
        example.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
        void Show() => example.Text = "Example: " + new DateTime(2019, 7, 4).ToString((string)month.SelectedItem, System.Globalization.CultureInfo.InvariantCulture);
        month.SelectionChanged += (_, _) => Show();
        Show();
        p.Children.Add(month);
        p.Children.Add(example);
        var low = new CheckBox { Content = "Also use uncertain dates (marked with ? in the list)", Margin = new(0, 10, 0, 0) };
        p.Children.Add(low);
        p.Children.Add(Label("Put the folders"));
        var here = new RadioButton { Content = "In place, inside the current folder", IsChecked = true, GroupName = "w" };
        var move = new RadioButton { Content = $"Move into {other}", IsEnabled = other is not null, GroupName = "w", Margin = new(0, 3, 0, 0) };
        var copy = new RadioButton { Content = $"Copy into {other}", IsEnabled = other is not null, GroupName = "w", Margin = new(0, 3, 0, 0) };
        p.Children.Add(here); p.Children.Add(move); p.Children.Add(copy);
        List<string> Keys() => boxes.Select(b => SortKeys.FirstOrDefault(k => k.Text == (string)b.SelectedItem)).Where(k => k.Text is not null).Select(k => k.Key.ToString()).Distinct().ToList();
        p.Children.Insert(1, Presets(state.SortPresets, x => x.Name, x =>
        {
            for (int i = 0; i < boxes.Count; i++) boxes[i].SelectedItem = (i < x.Levels.Count ? SortKeys.FirstOrDefault(k => k.Key.ToString() == x.Levels[i]).Text : null) ?? boxes[i].Items[0];
            month.SelectedItem = x.MonthFormat;
            if (month.SelectedIndex < 0) month.SelectedIndex = 0;
            low.IsChecked = x.UseUncertainDates;
        }, n => new(n, Keys(), (string)month.SelectedItem, low.IsChecked == true), () => store.Save(state)));
        o.Present("Sort into folders", new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, null,
            OverlayWindow.Button("Cancel", o.Finish),
            OverlayWindow.Button("Preview", () =>
            {
                state.SortLevels = Keys();
                var keys = state.SortLevels.Select(Enum.Parse<SortKey>).ToList();
                var options = new SortOptions(keys) { MonthFormat = (string)month.SelectedItem, AcceptLowConfidenceDates = low.IsChecked == true };
                var target = here.IsChecked == true ? null : other;
                o.Finish();
                go(options, target, copy.IsChecked != true);
            }, true));
    }

    public static void Rename(OverlayWindow o, AppState state, StateStore store, Action<RenameOptions> go)
    {
        TextBox Box(string text) => new() { Text = text, Width = 380, HorizontalAlignment = HorizontalAlignment.Left };
        var pattern = Box(state.RenamePattern);
        var (find, replace, start) = (Box(""), Box(""), Box("1"));
        var letters = new ComboBox { Width = 180, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = new[] { "Keep as is", "lower case", "UPPER CASE" }, SelectedIndex = 0 };
        var p = new StackPanel
        {
            Children =
            {
                Label("New name"), pattern,
                MainWindow.Text("You can use {name} {date} {time} {camera} {city} {country} {folder} {n}, with your own text between them. Formats are optional, such as {date:yyyyMMdd} or {n:0000}. The file type is always kept."),
                Label("Then replace"), find, Label("with"), replace, Label("Letters"), letters, Label("First number for {n}"), start
            }
        };
        p.Children.Insert(0, Presets(state.RenamePresets, x => x.Name, x => (pattern.Text, find.Text, replace.Text, letters.SelectedIndex) = (x.Pattern, x.Find, x.ReplaceWith, (int)x.Case),
            n => new(n, pattern.Text, find.Text, replace.Text, (LetterCase)letters.SelectedIndex), () => store.Save(state)));
        o.Present("Rename", new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, null,
            OverlayWindow.Button("Cancel", o.Finish),
            OverlayWindow.Button("Preview", () =>
            {
                state.RenamePattern = pattern.Text;
                var r = new RenameOptions(pattern.Text) { Find = find.Text, ReplaceWith = replace.Text, Case = (LetterCase)letters.SelectedIndex, StartNumber = int.TryParse(start.Text, out var n) ? n : 1 };
                o.Finish();
                go(r);
            }, true));
    }

    static readonly (CheckDepth Depth, string Text, string Help)[] Depths =
    [
        (CheckDepth.Identical, "Identical files", "Same size, then the same first and last 64 KB, then the same SHA-256 over the whole file. Fastest: whole files are read only for likely copies."),
        (CheckDepth.SamePicture, "Also the same picture with different tags", "Adds copies whose tags differ. The length of the picture data is read from each file's layout, and only pictures of the same length are read and hashed."),
        (CheckDepth.Visual, "Also visual matches", "Adds resized and recompressed copies and possible matches. Makes a fingerprint of every photo, so the first time over a large collection can take hours. Fingerprints are kept, so later checks are quicker.")
    ];

    static readonly (DuplicateOrder Order, string Text)[] Orders =
    [
        (DuplicateOrder.BigToSmall, "Big to small"), (DuplicateOrder.SmallToBig, "Small to big"), (DuplicateOrder.FolderPath, "By folder path, A to Z"),
        (DuplicateOrder.FileName, "By file name, A to Z"), (DuplicateOrder.OldToNew, "Old to new (date taken)"), (DuplicateOrder.NewToOld, "New to old (date taken)")
    ];

    /// <summary>The start window of Check this collection for duplicates: how far to look, and the order of the results.</summary>
    public static void CheckCollection(OverlayWindow o, string collection, AppState state, StateStore store, Action<CheckDepth, DuplicateOrder> go)
    {
        var p = new StackPanel { Children = { MainWindow.Text($"Looks for copies of the same photo anywhere in {collection}, with all its subfolders. Nothing is changed; you decide afterwards what happens to each copy.") } };
        p.Children.Add(Label("How deep to look"));
        var radios = Depths.Select(d =>
        {
            var r = new RadioButton { GroupName = "depth", IsChecked = d.Depth == state.CheckDepth, Margin = new(0, 6, 0, 0), Content = new StackPanel { Children = { new TextBlock { Text = d.Text, FontWeight = FontWeights.SemiBold }, new TextBlock { Text = d.Help, TextWrapping = TextWrapping.Wrap, MaxWidth = 640 } } } };
            System.Windows.Automation.AutomationProperties.SetName(r, d.Text);
            p.Children.Add(r);
            return r;
        }).ToList();
        p.Children.Add(Label("Sort the results"));
        var order = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = Orders.Select(x => x.Text).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(Orders, x => x.Order == state.DuplicateOrder)) };
        System.Windows.Automation.AutomationProperties.SetName(order, "Sort the results");
        p.Children.Add(order);
        p.Children.Add(MainWindow.Text("Sizes are those of the largest copy in each group, and dates the earliest date taken. Groups without a date come last."));
        o.Present("Check this collection for duplicates", new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, null,
            OverlayWindow.Button("Cancel", o.Finish),
            OverlayWindow.Button("Start checking", () =>
            {
                var depth = Depths[Math.Max(0, radios.FindIndex(r => r.IsChecked == true))].Depth;
                (state.CheckDepth, state.DuplicateOrder) = (depth, Orders[order.SelectedIndex].Order);
                store.Save(state);
                o.Finish();
                go(state.CheckDepth, state.DuplicateOrder);
            }, true));
    }

    public static void Ignored(OverlayWindow o, Catalog catalog, Action changed)
    {
        var list = new ListView();
        var g = new GridView();
        g.Columns.Add(new GridViewColumn { Header = "Ignored on", Width = 140, DisplayMemberBinding = new System.Windows.Data.Binding("Added") { StringFormat = "g", ConverterCulture = System.Globalization.CultureInfo.CurrentCulture } });
        g.Columns.Add(new GridViewColumn { Header = "Photos", Width = 620, DisplayMemberBinding = new System.Windows.Data.Binding("Label") });
        list.View = g;
        list.ItemsSource = catalog.Ignored();
        var dock = new DockPanel();
        var t = MainWindow.Text(list.Items.Count == 0 ? "No duplicates are being ignored." : "These raise no alert unless another copy turns up.");
        DockPanel.SetDock(t, Dock.Top);
        dock.Children.Add(t);
        dock.Children.Add(list);
        o.Present("Ignored duplicates", dock, null,
            OverlayWindow.Button("Stop ignoring selected", () =>
            {
                foreach (Catalog.IgnoredEntry i in list.SelectedItems) catalog.StopIgnoring(i.Id);
                list.ItemsSource = catalog.Ignored();
                changed();
            }),
            OverlayWindow.Button("Close", o.Finish, true));
    }

    /// <summary>The one action that cannot be undone, so it states what it removes and needs a tick and a click.</summary>
    public static void EmptyHolding(OverlayWindow o, MainWindow main, string folder)
    {
        var root = Trash.HoldingRoot(folder);
        var files = Directory.Exists(root) ? new DirectoryInfo(root).GetFiles("*", SearchOption.AllDirectories) : [];
        if (files.Length == 0) { main.Say($"There is no holding folder with files on {Path.GetPathRoot(root)}"); return; }
        var sure = new CheckBox { Content = "I understand that this cannot be undone" };
        var go = OverlayWindow.Button($"Delete {files.Length} file(s) for good", () =>
        {
            o.Finish();
            try { Directory.Delete(root, true); main.Say("Holding folder emptied."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { main.Say("Not everything could be removed: " + e.Message); }
            main.RefreshUndoSize();
        }, true, false);
        sure.Checked += (_, _) => go.IsEnabled = true;
        sure.Unchecked += (_, _) => go.IsEnabled = false;
        o.Present("Empty holding folder", new StackPanel { Children = { MainWindow.Text($"{root}\n\nholds {files.Length} deleted file(s), {Row.FormatSize(files.Sum(f => f.Length))}. Emptying it removes them permanently. Operations that deleted them can then no longer be undone."), sure } }, null,
            OverlayWindow.Button("Cancel", o.Finish), go);
    }

    /// <summary>Lists every undo location with its size. Nothing is ticked beforehand, and clearing asks once more, because it is permanent.</summary>
    public static void ClearUndo(OverlayWindow o, UndoLocations all, FolderRules rules, Action<List<UndoLocation>> clear)
    {
        static string Name(UndoLocation l) => l.IsHolding ? $"Files deleted from {Path.GetPathRoot(l.Folder)}" : "Previous versions of files whose tags, date or location you changed";
        var p = new StackPanel();
        if (all.Found.Count == 0) p.Children.Add(MainWindow.Text("There is no undo data to clear."));
        else p.Children.Add(MainWindow.Text("These places hold what Undo needs. Clearing one frees its space for good, and those changes can then no longer be undone. The photos and videos in your folders stay as they are."));
        var boxes = new List<(CheckBox Box, UndoLocation Location)>();
        var sum = MainWindow.Text("");
        var go = OverlayWindow.Button("Clear", () =>
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Location).ToList();
            var list = string.Join("\n\n", chosen.Select(l => $"{Name(l)}\n{l.Folder}\n{Row.FormatSize(l.Size)}, {l.Files.Count:N0} file(s)"));
            var warning = chosen.Any(l => l.IsHolding) ? "The deleted files are then gone for good, and the changes can no longer be undone." : "These changes can then no longer be undone. Your photos and videos stay as they are.";
            if (MessageBox.Show(o, $"Are you sure?\n\n{list}\n\n{warning}", "Clear Undo", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            o.Finish();
            clear(chosen);
        }, true, false);
        void Update()
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Location).ToList();
            go.IsEnabled = chosen.Count > 0;
            sum.Text = $"Selected: {Row.FormatSize(chosen.Sum(l => l.Size))} of {Row.FormatSize(all.Size)}";
        }
        foreach (var l in all.Found)
        {
            bool isProtected = rules.IsProtected(l.Folder);
            var size = new TextBlock { Text = Row.FormatSize(l.Size), FontWeight = FontWeights.SemiBold, Margin = new(16, 0, 0, 0) };
            var about = new StackPanel { Children = { new TextBlock { Text = Name(l), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = l.Folder, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = $"{l.Files.Count:N0} file(s)" + (isProtected ? ". In a Protected folder, so it cannot be cleared" : ""), Opacity = 0.7 } } };
            var box = new CheckBox { Content = about, IsEnabled = !isProtected };
            System.Windows.Automation.AutomationProperties.SetName(box, $"{Name(l)}, {l.Folder}, {Row.FormatSize(l.Size)}");
            box.Checked += (_, _) => Update();
            box.Unchecked += (_, _) => Update();
            boxes.Add((box, l));
            var row = new DockPanel { Margin = new(0, 10, 0, 0) };
            DockPanel.SetDock(size, Dock.Right);
            row.Children.Add(size);
            row.Children.Add(box);
            p.Children.Add(row);
        }
        if (all.Found.Count > 0) { sum.Margin = new(0, 14, 0, 8); p.Children.Add(sum); }
        if (all.Offline.Count > 0) p.Children.Add(MainWindow.Text("Not connected now, so not counted: " + string.Join(", ", all.Offline)));
        p.Children.Add(MainWindow.Text("Files in the Windows Recycle Bin are not counted here. Empty it in Windows."));
        Update();
        o.Present("Clear Undo", new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, null, OverlayWindow.Button("Cancel", o.Finish), go);
    }

    /// <summary>The version shown in Settings, from the project file.</summary>
    public static string Version => typeof(Forms).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false) is [System.Reflection.AssemblyInformationalVersionAttribute a, ..] ? a.InformationalVersion : "";

    public static void Settings(OverlayWindow o, MainWindow main, AppState s, StateStore store, Catalog catalog, Action<double> font, Action recheck)
    {
        var size = new Slider { Minimum = 10, Maximum = 22, Value = s.FontSize, Width = 260, HorizontalAlignment = HorizontalAlignment.Left, IsSnapToTickEnabled = true, TickFrequency = 1 };
        size.ValueChanged += (_, e) => { s.FontSize = e.NewValue; font(e.NewValue); o.FontSize = e.NewValue; };
        var open = OverlayWindow.Button("Open the folder with saved settings", () => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{store.Folder}\""))?.Dispose());
        open.HorizontalAlignment = HorizontalAlignment.Left;
        var clear = OverlayWindow.Button("Clear saved map pictures", () =>
        {
            try { var cache = Path.Combine(store.Folder, "Cache"); if (Directory.Exists(cache)) Directory.Delete(cache, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(o, e.Message, "Family Photo Consolidator"); }
        });
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        var strict = new ComboBox { Width = 420, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = new[] { "Strict: only call it a copy when there is hardly any doubt", "Normal", "Loose: also accept heavily compressed or changed copies" }, SelectedIndex = (int)s.Strictness };
        System.Windows.Automation.AutomationProperties.SetName(strict, "How alike two pictures must be");
        strict.SelectionChanged += (_, _) => { s.Strictness = (Strictness)strict.SelectedIndex; recheck(); };
        var export = OverlayWindow.Button("Export\u2026", () =>
        {
            var d = new Microsoft.Win32.SaveFileDialog { FileName = $"Photo Consolidator settings {DateTime.Now:yyyy-MM-dd}.zip", Filter = "Settings file|*.zip" };
            if (d.ShowDialog(o) != true) return;
            try { store.Export(catalog, s, d.FileName); MessageBox.Show(o, "Exported to\n" + d.FileName, "Family Photo Consolidator"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { MessageBox.Show(o, "The export failed: " + e.Message, "Family Photo Consolidator"); }
        });
        var import = OverlayWindow.Button("Import\u2026", () =>
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "Settings file|*.zip" };
            if (d.ShowDialog(o) != true) return;
            if (MessageBox.Show(o, "This replaces your folder marks, ignored duplicates, undo history, presets and settings with those from\n" + d.FileName + "\n\nIt happens the next time the app starts. The current ones are then kept in the Backups folder. No photo is changed.\n\nImport it?", "Family Photo Consolidator", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try { store.PrepareImport(d.FileName); main.Say("Close and reopen the app to use the imported settings."); MessageBox.Show(o, "Ready. Close and reopen the app to use the imported settings.", "Family Photo Consolidator"); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { MessageBox.Show(o, e.Message, "Family Photo Consolidator"); }
        });
        var carry = new StackPanel { Orientation = Orientation.Horizontal, Children = { export, import } };
        o.Present("Settings", new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new StackPanel { Children = { Label("Text size"), size, Label("How alike two pictures must be to count as the same photo"), strict, Label("Default time zone for dates"), EditForms.ZoneBox(s), Label("Saved state"), MainWindow.Text(store.Folder), open, clear, Label("Folder marks, ignored duplicates, undo history, presets and settings"), carry, Label("About"), MainWindow.Text("Family Photo Consolidator"), MainWindow.Text("Version " + Version) } } }, () => store.Save(s),
            OverlayWindow.Button("Close", () => { store.Save(s); o.Finish(); }, true));
    }

    public static void SaveCsv(Window owner, OperationResult r)
    {
        var d = new Microsoft.Win32.SaveFileDialog { FileName = $"results-{DateTime.Now:yyyy-MM-dd-HHmm}.csv", Filter = "CSV file|*.csv" };
        if (d.ShowDialog(owner) != true) return;
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        // Same columns as the list on screen, with the files that need attention first.
        var sb = new StringBuilder("Result,File,Reason,Action,To\r\n");
        foreach (var s in r.Steps.OrderBy(s => s.Status switch { StepStatus.Failed => 0, StepStatus.Skipped => 1, StepStatus.Done => 3, _ => 2 }))
            sb.AppendLine(string.Join(',', s.Status, Q(s.Source), Q(s.Detail), s.Kind, Q(s.Dest)));
        File.WriteAllText(d.FileName, sb.ToString(), new UTF8Encoding(true));
    }
}
