using Xunit;

namespace PhotoConsolidator.Tests;

/// <summary>
/// A test that needs Windows to open HEIC pictures. GitHub's build machines lack the add-on for that, so it is skipped there.
/// It always runs elsewhere: skipping whenever a HEIC picture fails to open would also hide a fault in the app.
/// </summary>
public sealed class HeicFactAttribute : FactAttribute
{
    public static bool NoHeicSupport => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    public HeicFactAttribute()
    {
        if (NoHeicSupport) Skip = "GitHub's build machines cannot open HEIC pictures.";
    }
}