using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PhotoConsolidator.Core;

/// <summary>How the user confirmed that a file name is to be read.</summary>
/// <param name="Year">For names that do not say the year.</param>
/// <param name="YearFromFolder">Take the missing year from the folder name where it has one; Year is used for the rest.</param>
public sealed record NameReading(string Pattern, int? Year = null, bool YearFromFolder = false);

/// <summary>What a name says, which can be less than a full date.</summary>
public readonly record struct NameDate(int? Year, int? Month, int? Day, TimeSpan? Time);

/// <param name="Mark">Keyword for an approximate date, or empty if the day is known.</param>
public readonly record struct ResolvedName(DateTime Local, string Mark, bool TimeFromName);

/// <summary>Names written the same way, with the ways they could be read, most likely first.</summary>
public sealed record NameGroup(List<FileRecord> Files, List<NameCandidate> Readings);
public sealed record NameCandidate(string Pattern, int Fits);

/// <summary>A pattern such as {YY}{MM}{DD}_{hh}{mm}{ss}*, where * is any text and # any number.</summary>
public sealed partial class NamePattern
{
    static readonly (string Token, string Regex, string Words)[] Tokens =
    [
        ("YYYY", "[0-9]{4}", "year"), ("YY", "[0-9]{2}", "year"), ("MMM", MonthNames.Regex, "month name"), ("MM", "[0-9]{2}", "month"), ("M", "[0-9]{1,2}", "month"),
        ("DD", "[0-9]{2}", "day"), ("D", "[0-9]{1,2}", "day"), ("hh", "[0-9]{2}", "hour"), ("h", "[0-9]{1,2}", "hour"), ("mm", "[0-9]{2}", "minute"), ("m", "[0-9]{1,2}", "minute"),
        ("ss", "[0-9]{2}", "second"), ("s", "[0-9]{1,2}", "second"), ("fff", "[0-9]{3}", "thousandths"), ("tt", "am|pm", "AM/PM")
    ];
    const string Known = "{YYYY} {YY} {MM} {M} {MMM} {DD} {D} {hh} {h} {mm} {m} {ss} {s} {fff} {tt}";
    static readonly ConcurrentDictionary<string, (NamePattern?, string?)> Cache = new(StringComparer.Ordinal);

    readonly Regex _regex;
    readonly HashSet<char> _has;
    public bool NeedsYear => !_has.Contains('Y');
    /// <summary>The order of the parts in plain words.</summary>
    public string Words { get; }

    NamePattern(Regex regex, HashSet<char> has, string words) => (_regex, _has, Words) = (regex, has, words);

    /// <returns>The pattern, or what is wrong with it.</returns>
    public static (NamePattern? Pattern, string? Problem) Parse(string text) => Cache.GetOrAdd(text.Trim(), Build);

    static (NamePattern?, string?) Build(string text)
    {
        if (text.Length == 0) return (null, "Enter a pattern.");
        var parts = Part().Matches(text).Select(m => m.Value).ToList();
        var rx = new StringBuilder("^");
        var has = new HashSet<char>();
        var words = new List<string>();
        const string NotAfterDigit = "(?<![0-9])", NotBeforeDigit = "(?![0-9])";
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            bool open = i == 0 || parts[i - 1] is "*", shut = i == parts.Count - 1 || parts[i + 1] is "*";
            if (p == "*") { rx.Append(".*?"); continue; }
            if (p == "#") { rx.Append(NotAfterDigit + "[0-9]+" + NotBeforeDigit); continue; }
            if (p.Length > 2 && p[0] == '{' && p[^1] == '}')
            {
                var t = Tokens.FirstOrDefault(x => x.Token == p[1..^1]);
                if (t.Token is null) return (null, $"{p} is not known. You can use {Known}.");
                // M is the month and m the minute, so capitals matter.
                if (!has.Add(t.Token[0])) return (null, $"The {t.Words} appears twice.");
                words.Add(t.Words);
                bool digits = t.Token is not ("MMM" or "tt");
                rx.Append(open && digits ? NotAfterDigit : "").Append($"(?<{t.Token[0]}>{t.Regex})").Append(shut && digits ? NotBeforeDigit : "");
                continue;
            }
            if (p is "{" or "}") return (null, "A { or } is missing. Each part of the date goes in braces, such as {YYYY}.");
            rx.Append(Regex.Escape(p));
        }
        bool Has(char c) => has.Contains(c);
        if (!Has('Y') && !(Has('M') && Has('D'))) return (null, "The pattern needs at least a year, or a month and a day.");
        if (Has('D') && !Has('M')) return (null, "The pattern has a day but no month.");
        if ((Has('h') || Has('m') || Has('s') || Has('f') || Has('t')) && !Has('D')) return (null, "The pattern has a time but no day.");
        if (Has('m') && !Has('h') || Has('s') && !Has('m') || Has('f') && !Has('s') || Has('t') && !Has('h')) return (null, "Part of the time is missing from the pattern.");
        return (new(new Regex(rx.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)), has, string.Join(", ", words)), null);
    }

    /// <summary>Null if the name does not fit or what it says cannot be a date.</summary>
    public NameDate? Read(string stem)
    {
        Match m;
        try { m = _regex.Match(stem); } catch (RegexMatchTimeoutException) { return null; }
        if (!m.Success) return null;
        string? Text(char c) => _has.Contains(c) ? m.Groups[c.ToString()].Value : null;
        int? Number(char c) => Text(c) is { } s ? int.Parse(s, CultureInfo.InvariantCulture) : null;

        var year = Number('Y');
        // Two digits mean the most recent year that is not in the future.
        if (Text('Y') is { Length: 2 }) year += DateTime.Today.Year / 100 * 100 - (year > DateTime.Today.Year % 100 ? 100 : 0);
        var month = Text('M') is { } name && !char.IsAsciiDigit(name[0]) ? MonthNames.Number(name) : Number('M');
        var day = Number('D');
        TimeSpan? time = null;
        if (Number('h') is { } h)
        {
            var (mi, s) = (Number('m') ?? 0, Number('s') ?? 0);
            if (Text('t') is { } half)
            {
                if (h is < 1 or > 12) return null;
                h = h % 12 + (half.StartsWith("p", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
            }
            if (h > 23 || mi > 59 || s > 59) return null;
            time = new(h, mi, s);
        }
        // 2000 was a leap year, so 29 February is accepted while the year is unknown.
        var (y, mo) = (year ?? 2000, month ?? 1);
        if (y is < 1840 or > 9998 || mo is < 1 or > 12 || (day ?? 1) < 1 || (day ?? 1) > DateTime.DaysInMonth(y, mo)) return null;
        if (year is not null && !MetadataReader.IsPlausible(new DateTime(y, mo, day ?? 1) + (time ?? TimeSpan.FromHours(day is null ? 0.5 : 12)))) return null;
        return new(year, month, day, time);
    }

    [GeneratedRegex(@"\{[A-Za-z]*\}|[*#{}]|[^*#{}]+")]
    private static partial Regex Part();
}

static class MonthNames
{
    static readonly Dictionary<string, int> Names = All();
    public static readonly string Regex = string.Join("|", Names.Keys.OrderByDescending(k => k.Length).Select(System.Text.RegularExpressions.Regex.Escape));
    public static int? Number(string name) => Names.TryGetValue(name, out var n) ? n : null;

    static Dictionary<string, int> All()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Sept"] = 9 };
        foreach (var c in new[] { CultureInfo.InvariantCulture, CultureInfo.CurrentCulture })
            for (int i = 0; i < 12; i++)
                foreach (var n in new[] { c.DateTimeFormat.MonthNames[i], c.DateTimeFormat.AbbreviatedMonthNames[i].TrimEnd('.') })
                    if (n.Length > 2 && n.All(char.IsLetter)) d.TryAdd(n, i + 1);
        return d;
    }
}

/// <summary>Proposes how names could be read. Nothing is used until the user has confirmed a reading.</summary>
public static partial class NameDates
{
    // One string for each number in the name.
    static readonly string[][] Dates =
    [
        ["YYYYMMDDhhmmss"], ["YYMMDDhhmmss"], ["YYYYMMDDhhmm"], ["MMDDYYhhmmss"], ["DDMMYYhhmmss"], ["YYMMDDhhmm"], ["MMDDYYhhmm"], ["DDMMYYhhmm"], ["MMDDhhmmss"],
        ["YYYY", "M", "D"], ["M", "D", "YYYY"], ["D", "M", "YYYY"], ["YYYY", "D", "M"], ["YY", "MM", "DD"], ["MM", "DD", "YY"], ["DD", "MM", "YY"],
        ["MMM", "D", "YYYY"], ["D", "MMM", "YYYY"], ["YYYY", "MMM", "D"], ["D", "MMM", "YY"], ["MMM", "D", "YY"],
        ["YYYYMMDD"], ["MMDDYYYY"], ["DDMMYYYY"], ["YYYYDDMM"], ["MMDDhhmm"], ["YYMMDD"], ["MMDDYY"], ["DDMMYY"],
        ["YYYY", "MM"], ["MM", "YYYY"], ["MMM", "YYYY"], ["YYYY", "MMM"], ["YYYYMM"], ["MMYYYY"], ["MMM", "D"], ["D", "MMM"], ["MM", "DD"], ["DD", "MM"],
        ["MMDD"], ["DDMM"], ["YYYY"], ["YYMM"], ["MMYY"]
    ];
    static readonly string[][] Times = [["hhmmssfff"], ["hhmmss"], ["hhmm"], ["h", "mm", "ss"], ["h", "mm"]];
    static bool DayFirst => CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern.TrimStart('\'', ' ').StartsWith('d');

    /// <summary>Groups names that are written alike. Groups without readings have nothing in them that looks like a date.</summary>
    public static List<NameGroup> Groups(IEnumerable<FileRecord> files)
    {
        var byShape = files.GroupBy(f => string.Concat(Split(Stem(f)).Select(s => s.Kind == 'T' ? Literal(s.Text) : s.Kind + (s.Kind == 'D' ? s.Text.Length.ToString(CultureInfo.InvariantCulture) : "") + ";")));
        // Differences in the rest of the name do not matter when the same readings come out.
        var merged = byShape.Select(g => (Files: g.ToList(), Ways: Possible(Split(Stem(g.First()))))).GroupBy(g => string.Join("\n", g.Ways));
        return merged.Select(g =>
        {
            var all = g.SelectMany(x => x.Files).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var ways = g.First().Ways.Select((p, n) =>
            {
                var read = all.Select(f => NamePattern.Parse(p).Pattern?.Read(Stem(f))).OfType<NameDate>().ToList();
                return (Way: new NameCandidate(p, read.Count), Share: (double)read.Count / all.Count, Recent: read.Count(d => d.Year >= 1990) / (double)Math.Max(1, read.Count), n);
            }).Where(x => x.Share >= 0.8).OrderByDescending(x => Math.Round(x.Share * 20)).ThenByDescending(x => Math.Round(x.Recent * 10)).ThenBy(x => x.n);
            return new NameGroup(all, ways.Select(x => x.Way).Take(10).ToList());
        }).OrderByDescending(g => g.Readings.Count > 0).ThenByDescending(g => g.Files.Count).ToList();
    }

    public static string Stem(FileRecord f) => Path.GetFileNameWithoutExtension(f.Path);

    /// <summary>The date a confirmed reading gives this file, or null if the name does not fit or the year is missing.</summary>
    public static ResolvedName? Resolve(FileRecord f, NameReading r)
    {
        if (NamePattern.Parse(r.Pattern).Pattern?.Read(Stem(f)) is not { } d) return null;
        if ((d.Year ?? (r.YearFromFolder ? FolderYear(f.Folder) : null) ?? r.Year) is not { } y || y is < 1840 or > 9998) return null;
        ResolvedName? result;
        if (d.Month is not { } m) result = new(new(y, 7, 1, 12, 0, 0), "approximate date: year", false);
        else if (d.Day is not { } day) result = new(new(y, m, 1, 12, 0, 0), "approximate date: month", false);
        else if (day > DateTime.DaysInMonth(y, m)) return null;
        else
        {
            // A name without a time keeps the time the file already knows.
            var known = f.Info is { Taken: { } t, LowConfidenceDate: false, ApproximateTo: null, TakenFrom: DateSource.Embedded or DateSource.Sidecar } ? t.TimeOfDay : new TimeSpan(12, 0, 0);
            result = new(new DateTime(y, m, day) + (d.Time ?? known), "", d.Time is not null);
        }
        return result.Value.Mark.Length > 0 ? y <= DateTime.Today.Year ? result : null : MetadataReader.IsPlausible(result.Value.Local) ? result : null;
    }

    /// <summary>The year in the nearest folder name that has exactly one, such as "Italy 2014".</summary>
    public static int? FolderYear(string folder)
    {
        for (int up = 0; up < 3 && Path.GetFileName(folder) is { Length: > 0 } name; up++, folder = Path.GetDirectoryName(folder) ?? "")
        {
            var years = Year().Matches(name).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).Where(y => y >= 1840 && y <= DateTime.Today.Year).Distinct().ToList();
            if (years.Count == 1) return years[0];
            if (years.Count > 1) return null;
        }
        return null;
    }

    /// <param name="Kind">D for a number, N for the name of a month, T for other text.</param>
    readonly record struct Seg(char Kind, string Text);

    static List<Seg> Split(string stem)
    {
        var list = new List<Seg>();
        int at = 0;
        foreach (Match m in Pieces.Matches(stem))
        {
            if (m.Index > at) list.Add(new('T', stem[at..m.Index]));
            list.Add(new(char.IsAsciiDigit(m.Value[0]) ? 'D' : 'N', m.Value));
            at = m.Index + m.Length;
        }
        if (at < stem.Length) list.Add(new('T', stem[at..]));
        return list;
    }

    static readonly Regex Pieces = new($@"[0-9]+|(?<!\p{{L}})(?:{MonthNames.Regex})(?!\p{{L}})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Punctuation is kept, words become *, since they often differ from name to name.</summary>
    static string Literal(string text) => text.Any(char.IsLetter) || text.IndexOfAny(['{', '}', '*', '#']) >= 0 ? "*" : text;

    static List<string> Possible(List<Seg> name)
    {
        var found = new List<(string Pattern, double Rank)>();
        var lead = "";
        for (int start = 0; start < name.Count; start++)
        {
            if (name[start].Kind != 'T')
                for (int n = 0; n < Dates.Length; n++)
                {
                    if (Fit(name, start, Dates[n]) is not { } date) continue;
                    var order = string.Concat(Dates[n]);
                    double rank = n + (DayFirst && order.StartsWith('M') && order.Contains('D') && !order.StartsWith("MMM", StringComparison.Ordinal) ? 1.5 : 0);
                    if (!order.Contains('h'))
                        foreach (var t in Times)
                        {
                            int from = date.Next;
                            var gap = "";
                            if (from < name.Count && name[from].Kind == 'T') gap = name[from++].Text;
                            if (gap.Length == 0 || !TimeGap().IsMatch(gap) || Fit(name, from, t) is not { } time) continue;
                            var half = time.Next < name.Count && Half().Match(name[time.Next].Text) is { Success: true } h ? h.Groups[1].Value + "{tt}" : "";
                            // Text that follows AM or PM is covered by the closing *.
                            found.Add((lead + date.Text + gap + time.Text + half + "*", rank));
                        }
                    found.Add((lead + date.Text + "*", rank + (order.Contains('h') ? 0 : 0.2)));
                }
            lead += name[start].Kind switch { 'D' => "#", 'N' => "*", _ => Literal(name[start].Text) };
            lead = lead.Replace("**", "*");
        }
        return found.OrderBy(f => f.Rank).Select(f => f.Pattern).Distinct().ToList();
    }

    static (string Text, int Next)? Fit(List<Seg> name, int at, string[] wanted)
    {
        var text = new StringBuilder();
        for (int k = 0; k < wanted.Length; k++)
        {
            if (k > 0 && at < name.Count && name[at].Kind == 'T')
            {
                var gap = name[at++].Text;
                if (gap.Length > 3 || Literal(gap) == "*") return null;
                text.Append(gap);
            }
            else if (k > 0 && name[at - 1].Kind == 'D' && at < name.Count && name[at].Kind == 'D') return null;
            if (at >= name.Count) return null;
            var (kind, s) = (name[at].Kind, name[at].Text);
            if (kind == 'T' || kind == 'N' != (wanted[k] == "MMM")) return null;
            if (kind == 'D' && (wanted[k].Length == 1 ? s.Length > 2 : s.Length != wanted[k].Length)) return null;
            text.Append(Chunk().Replace(wanted[k], "{$0}"));
            at++;
        }
        return (text.ToString(), at);
    }

    [GeneratedRegex("YYYY|YY|MMM|MM|M|DD|D|hh|h|mm|m|ss|s|fff")]
    private static partial Regex Chunk();
    [GeneratedRegex(@"^(?:[^\p{L}{}*#]{1,3}|[ ,._-]*(?:T|at)[ ._-]*)$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeGap();
    [GeneratedRegex(@"^([ ._-]?)(?:am|pm)(?!\p{L})", RegexOptions.IgnoreCase)]
    private static partial Regex Half();
    [GeneratedRegex(@"(?<![0-9])(?:1[89]|20)[0-9]{2}(?![0-9])")]
    private static partial Regex Year();
}
