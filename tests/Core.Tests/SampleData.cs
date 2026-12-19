using Xunit;

namespace PhotoConsolidator.Tests;

/// <summary>Writes a small sample library for trying the app by hand. Does nothing unless FPC_SAMPLES names an empty or missing folder.</summary>
public class SampleData : Fixture
{
    [Fact]
    public void Write_samples_when_asked()
    {
        var to = Environment.GetEnvironmentVariable("FPC_SAMPLES");
        if (string.IsNullOrEmpty(to)) return;
        Assert.False(Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any(), "The sample folder must be empty.");
        var t = new DateTime(2018, 6, 9, 14, 0, 0);
        for (int i = 1; i <= 12; i++) Photo($@"s\Library\Wedding\Ceremony\IMG_{i:000}.jpg", i, t.AddMinutes(i * 4), "Canon EOS 80D");
        for (int i = 13; i <= 20; i++) Photo($@"s\Library\General\2019\IMG_{i:000}.jpg", i, t.AddMonths(i), "Pixel 3");
        Directory.CreateDirectory(P(@"s\Library\From Others\Aunt Sue"));
        File.Copy(P(@"s\Library\Wedding\Ceremony\IMG_003.jpg"), P(@"s\Library\From Others\Aunt Sue\DSC_9.jpg"));
        Compress(P(@"s\Library\Wedding\Ceremony\IMG_005.jpg"), @"s\Library\From Others\Aunt Sue\whatsapp.jpg", 900, 70, true);
        for (int i = 1; i <= 4; i++) File.Copy(P($@"s\Library\Wedding\Ceremony\IMG_{i:000}.jpg"), Path.Combine(Dir("s", "Old Backup", "Camera"), $"IMG_{i:000}.jpg"));
        Compress(P(@"s\Library\Wedding\Ceremony\IMG_006.jpg"), @"s\Old Backup\Camera\IMG_006.jpg", 1000, 75, true);
        for (int i = 30; i <= 40; i++) Photo($@"s\Old Backup\Camera\IMG_{i:000}.jpg", i, t.AddDays(i * 25), i % 2 == 0 ? "Canon EOS 80D" : "Pixel 3");
        Photo(@"s\Old Backup\Camera\IMG_010.jpg", 55, t.AddYears(1));
        Photo(@"s\Old Backup\Camera\scan.jpg", 56, null, null);
        Text(@"s\Old Backup\Camera\notes.txt", "Not a photo.");
        CopyAll(P("s"), to);
    }

    static void CopyAll(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(d.Replace(from, to));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, f.Replace(from, to));
    }
}
