namespace Tabularasa.Testing.Tests;

[TestClass]
public sealed class ScrubTests
{
    /// <summary>Catches independent GUID numbering that loses relationships, case mismatches, or scrubbing Guid.Empty.</summary>
    [TestMethod]
    public void Guids_EqualValuesSharePlaceholderAndEmptyGuidStaysLiteral()
    {
        var input = "a=550e8400-e29b-41d4-a716-446655440000 " +
            "b=660e8400-e29b-41d4-a716-446655440000 " +
            "sameAsA=550E8400-E29B-41D4-A716-446655440000 " +
            "empty=00000000-0000-0000-0000-000000000000";

        var actual = Scrub.Volatile(input);

        Assert.AreEqual(
            "a=<guid_1> b=<guid_2> sameAsA=<guid_1> empty=00000000-0000-0000-0000-000000000000",
            actual);
    }

    /// <summary>Catches leaving ISO/German/US dates raw, splitting timestamps into durations, or scrubbing version numbers.</summary>
    [TestMethod]
    public void Dates_IsoGermanAndUsFormatsAreScrubbedWithoutTouchingVersions()
    {
        var input = "iso1=2026-12-30T08:15:30.123+01:00 " +
            "iso2=2026-12-30T08:15:30.123+01:00 " +
            "de=30.12.2026 08:15:30 " +
            "us=12/30/2026 8:15:30 AM " +
            "day=2026-12-31 " +
            "sdk=10.0.101";

        var actual = Scrub.Volatile(input);

        Assert.AreEqual(
            "iso1=<date_1> iso2=<date_1> de=<date_2> us=<date_3> day=<date_4> sdk=10.0.101",
            actual);
    }

    /// <summary>Catches leaving TimeSpan or unit durations raw, or corrupting decimal money amounts.</summary>
    [TestMethod]
    public void Durations_TimeSpansAndUnitDurationsAreScrubbedWithoutTouchingAmounts()
    {
        var input = "a=00:00:01.2345678 b=00:00:01.2345678 c=12,5 ms d=42ms e=1.5s price=100,50 EUR";

        var actual = Scrub.Volatile(input);

        Assert.AreEqual(
            "a=<duration_1> b=<duration_1> c=<duration_2> d=<duration_3> e=<duration_4> price=100,50 EUR",
            actual);
    }

    /// <summary>Catches path separator drift between Windows/JSON/Unix, temp paths with embedded dates/GUIDs, or scrubbing API routes.</summary>
    [TestMethod]
    public void Paths_WindowsUnixUncAndJsonPathsSharePlaceholderWhileRoutesStayIntact()
    {
        var input = """
            win=C:\Temp\2026-12-30\a.txt
            json="C:\\Temp\\2026-12-30\\a.txt"
            slash=C:/Temp/2026-12-30/a.txt
            unc=\\fileserver\share\out.csv
            uncJson="\\\\fileserver\\share\\out.csv"
            unix=/tmp/run-550e8400-e29b-41d4-a716-446655440000/report.txt.
            route=/api/work-items
            url=https://example.com/Users/profile
            """;

        var actual = Scrub.Volatile(input);

        var expected = """
            win=<path_1>
            json="<path_1>"
            slash=<path_1>
            unc=<path_2>
            uncJson="<path_2>"
            unix=<path_3>.
            route=/api/work-items
            url=https://example.com/Users/profile
            """;
        Assert.AreEqual(expected, actual);
    }

    /// <summary>Catches leaking part of a Windows user profile or temp path when the user folder contains a space.</summary>
    [TestMethod]
    public void Paths_RuntimeRootsWithSpacesAreScrubbedAcrossRawAndJsonOutput()
    {
        var input = """raw=C:\Users\First Last\AppData\Local\Temp\out.csv json="C:\\Users\\First Last\\AppData\\Local\\Temp\\out.csv" """;

        var actual = Scrub.Volatile(input, [@"C:\Users\First Last\AppData\Local\Temp"]);

        Assert.AreEqual("""raw=<path_1> json="<path_1>" """, actual);
    }
}
