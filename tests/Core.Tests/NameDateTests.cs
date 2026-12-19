using PhotoConsolidator.Core;
using Xunit;
using Xunit.Abstractions;

namespace PhotoConsolidator.Tests;

public sealed class NameDateTests(ITestOutputHelper log) : Fixture
{
    static FileRecord F(string name, string folder = @"X:\p") => new() { Path = Path.Combine(folder, name), Kind = MediaKind.Photo };
    static MediaInfo Info(string f) => MetadataReader.Read(Scanner.Describe(f)!);
    static EditOptions FromName(Dictionary<string, NameReading> names, bool replace = false) => new() { Date = DateMode.FromFile, Names = names, ReplaceExisting = replace };
    static DateTime? First(string name) => NameDates.Groups([F(name)])[0].Readings.FirstOrDefault() is { } r ? NameDates.Resolve(F(name), new(r.Pattern, 2001))?.Local : null;

    [Theory]
    [InlineData("070527_114544_1.jpg", "2007-05-27 11:45:44")]
    [InlineData("IMG_20190704_153000.jpg", "2019-07-04 15:30:00")]
    [InlineData("PXL_20261210_130704834.jpg", "2026-12-10 13:07:04")]
    [InlineData("IMG-20190704-WA0001.jpg", "2019-07-04 12:00:00")]
    [InlineData("Screenshot 2019-07-04 at 3.15.22 PM.png", "2019-07-04 15:15:22")]
    [InlineData("Beach 4 Jul 1987 (3).jpg", "1987-07-04 12:00:00")]
    [InlineData("July 4, 2007.jpg", "2007-07-04 12:00:00")]
    [InlineData("scan 12 2007-5-27.jpg", "2007-05-27 12:00:00")]
    [InlineData("20190704T153000.jpg", "2019-07-04 15:30:00")]
    [InlineData("Christmas 1975.jpg", "1975-07-01 12:00:00")]
    public void TheLikelyReading_ComesFirst(string name, string expected)
    {
        foreach (var r in NameDates.Groups([F(name)])[0].Readings) log.WriteLine($"{r.Pattern}  {NameDates.Resolve(F(name), new(r.Pattern, 2001))}");
        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), First(name));
    }

    [Fact]
    public void AllNamesOfAKind_DecideWhatFits()
    {
        // The second number goes above 12, so it has to be the day; read as day-month-year these are not dates.
        var g = Assert.Single(NameDates.Groups([F("052707_1.jpg"), F("053107_2.jpg"), F("061507_11.jpg")]));
        Assert.Equal("{MM}{DD}{YY}*", g.Readings[0].Pattern);
        Assert.DoesNotContain(g.Readings, r => r.Pattern.StartsWith("{DD}{MM}", StringComparison.Ordinal));
        // A camera's counter is not a date.
        Assert.DoesNotContain(NameDates.Groups(Enumerable.Range(3, 200).Select(n => F($"IMG_{n * 37:0000}.jpg")))[0].Readings, r => r.Pattern.Contains("{DD}"));
        Assert.Empty(NameDates.Groups([F("Grandma.jpg"), F("DSC12345.jpg")]).SelectMany(x => x.Readings));
        // Different ways of writing are asked about separately.
        Assert.Equal(2, NameDates.Groups([F("070527_114544.jpg"), F("2007-05-27.jpg"), F("070528_101010_2.jpg")]).Count);
    }

    [Fact]
    public void MissingYear_ComesFromTheUserOrTheFolder()
    {
        var r = new NameReading("{MM}{DD}_{hh}{mm}*");
        Assert.Null(NameDates.Resolve(F("0704_1530.jpg"), r));
        Assert.Equal(new DateTime(1998, 7, 4, 15, 30, 0), NameDates.Resolve(F("0704_1530.jpg"), r with { Year = 1998 })!.Value.Local);
        var both = r with { Year = 1998, YearFromFolder = true };
        Assert.Equal(2014, NameDates.Resolve(F("0704_1530.jpg", @"X:\Italy 2014\phone"), both)!.Value.Local.Year);
        Assert.Equal(1998, NameDates.Resolve(F("0704_1530.jpg", @"X:\2013-2014"), both)!.Value.Local.Year);
        Assert.Null(NameDates.Resolve(F("0229_1530.jpg"), r with { Year = 2001 }));
    }

    [Theory]
    [InlineData("{MM}_{hh}")] [InlineData("{YYYY}{DD}")] [InlineData("{YYYY}{YY}{MM}")] [InlineData("{XX}{YYYY}")] [InlineData("{YYYY")] [InlineData("")] [InlineData("{YYYY}{MM}{hh}")] [InlineData("{YYYY}{MM}{DD}{mm}")]
    public void ImpossiblePatterns_AreExplained(string pattern)
    {
        var (p, why) = NamePattern.Parse(pattern);
        log.WriteLine(why);
        Assert.Null(p);
        Assert.NotNull(why);
    }

    [Fact]
    public void OnlyConfirmedNames_AreUsed_AndExistingDatesStay()
    {
        var taken = new DateTime(2010, 1, 2, 3, 4, 5);
        var (a, b, dated, odd) = (Photo("a/070527_114544_1.jpg", 1), Photo("a/IMG_20150203_040506.jpg", 2), Photo("a/070527_114545_1.jpg", 3, taken), Photo("a/079927_114544_1.jpg", 4));
        var reading = new NameReading("{YY}{MM}{DD}_{hh}{mm}{ss}*");
        var plan = Planner.Edit([a, b, dated, odd], FromName(new(StringComparer.OrdinalIgnoreCase) { [a] = reading, [dated] = reading, [odd] = reading }), Rules);
        Assert.Equal(new[] { a }, plan.Items.Where(i => i.Outcome != Outcome.NoChange).Select(i => i.Source.Path));
        Assert.Contains(plan.Notes, n => n.StartsWith("1 value(s) are filled in, 0 replace", StringComparison.Ordinal));
        Assert.All(Run(plan).Steps, s => Assert.Equal(StepStatus.Done, s.Status));
        Assert.Equal((new DateTime(2007, 5, 27, 11, 45, 44), DateSource.Embedded), (Info(a).Taken!.Value, Info(a).TakenFrom));
        Assert.Equal(taken, Info(dated).Taken);
        // Asking for it replaces an existing date.
        Run(Planner.Edit([dated], FromName(new() { [dated] = reading }, true), Rules));
        Assert.Equal(new DateTime(2007, 5, 27, 11, 45, 45), Info(dated).Taken);
    }

    [Fact]
    public void NameWithOnlyAYearOrMonth_GivesAnApproximateDate()
    {
        var (y, m) = (Photo("a/Christmas 1975.jpg", 1), Photo("a/1975-12.jpg", 2));
        Run(Planner.Edit([y, m], FromName(new() { [y] = new("*{YYYY}*"), [m] = new("{YYYY}-{MM}*") }), Rules));
        Assert.Equal(("year", 1975), (Info(y).ApproximateTo, Info(y).Taken!.Value.Year));
        Assert.Equal(("month", new DateTime(1975, 12, 1, 12, 0, 0)), (Info(m).ApproximateTo, Info(m).Taken!.Value));
    }

    [Fact]
    public void FolderName_IsOnlyUsedWhenAskedFor()
    {
        var f = Photo("2012-05-06 Picnic/x.jpg", 1);
        Assert.Equal(Outcome.NoChange, Planner.Edit([f], FromName([]), Rules).Items[0].Outcome);
        Run(Planner.Edit([f], FromName([]) with { ElseFolder = true }, Rules));
        Assert.Equal((new DateTime(2012, 5, 6), DateSource.Embedded), (Info(f).Taken!.Value.Date, Info(f).TakenFrom));
    }
}
