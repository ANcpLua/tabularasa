using System.Text;

namespace Tabularasa.Testing.Tests;

[TestClass]
public sealed class GoldenTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeTestFile;

    public GoldenTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-golden-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _fakeTestFile = Path.Combine(_tempDir, "SampleTests.cs");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    /// <summary>Catches silently accepting a missing golden file, skipping .received output, or omitting the accept command.</summary>
    [TestMethod]
    public void MissingVerifiedFile_FailsWritesReceivedNeverCreatesVerifiedAndNamesAcceptCommand()
    {
        var verified = Path.Combine(_tempDir, "SampleTests.NewCase.verified.txt");
        var received = Path.Combine(_tempDir, "SampleTests.NewCase.received.txt");

        var ex = Assert.ThrowsExactly<GoldenMismatchException>(() =>
            Golden.Check("first line\nsecond line", sourceFile: _fakeTestFile, memberName: "NewCase"));

        Assert.IsFalse(File.Exists(verified), "Golden.Check must never create .verified automatically.");
        Assert.IsTrue(File.Exists(received), "Golden.Check must write .received next to the test.");
        Assert.AreEqual("first line\nsecond line\n", File.ReadAllText(received, Encoding.UTF8));
        Assert.Contains("SampleTests.NewCase.verified.txt", ex.Message);
        Assert.Contains("first line", ex.Message);
        Assert.Contains("Accept with:", ex.Message);
        Assert.Contains(received, ex.Message);
    }

    /// <summary>Catches wrong differing line numbers, hiding expected/actual text, or overwriting .verified on mismatch.</summary>
    [TestMethod]
    public void Mismatch_ReportsFirstDifferingLineBothVersionsAndWritesReceived()
    {
        var verified = Path.Combine(_tempDir, "SampleTests.Totals.verified.txt");
        var received = Path.Combine(_tempDir, "SampleTests.Totals.received.txt");
        File.WriteAllText(verified, "line 1\nTotal: 100.00\nline 3\n", new UTF8Encoding(false));

        var ex = Assert.ThrowsExactly<GoldenMismatchException>(() =>
            Golden.Check("line 1\nTotal: 105.00\nline 3", sourceFile: _fakeTestFile, memberName: "Totals"));

        Assert.AreEqual("line 1\nTotal: 100.00\nline 3\n", File.ReadAllText(verified, Encoding.UTF8));
        Assert.AreEqual("line 1\nTotal: 105.00\nline 3\n", File.ReadAllText(received, Encoding.UTF8));
        Assert.Contains("(line 2)", ex.Message);
        Assert.Contains("expected: Total: 100.00", ex.Message);
        Assert.Contains("actual:   Total: 105.00", ex.Message);
        Assert.Contains("Accept with:", ex.Message);
    }

    /// <summary>Catches CRLF vs LF diffs, UTF-8 BOM diffs, writing BOM/CRLF into .received, or leaving stale .received behind.</summary>
    [TestMethod]
    public void MatchingVerifiedFile_IgnoresCrlfAndUtf8BomAndDeletesStaleReceived()
    {
        var verified = Path.Combine(_tempDir, "SampleTests.LineEndings.verified.txt");
        var received = Path.Combine(_tempDir, "SampleTests.LineEndings.received.txt");
        byte[] bomAndCrlf = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Zeile 1\r\nZeile 2\r\n")];
        File.WriteAllBytes(verified, bomAndCrlf);
        File.WriteAllText(received, "stale output", new UTF8Encoding(false));

        Golden.Check("Zeile 1\nZeile 2", sourceFile: _fakeTestFile, memberName: "LineEndings");

        Assert.IsFalse(File.Exists(received), "Stale .received file must be removed once the golden matches.");

        // Also check that written .received files never contain UTF-8 BOM or CR bytes.
        Assert.ThrowsExactly<GoldenMismatchException>(() =>
            Golden.Check("\uFEFFZeile 1\r\nGeändert", sourceFile: _fakeTestFile, memberName: "LineEndings"));
        var writtenBytes = File.ReadAllBytes(received);
        Assert.IsFalse(writtenBytes is [0xEF, 0xBB, 0xBF, ..], ".received must not have a UTF-8 BOM.");
        Assert.DoesNotContain((byte)'\r', writtenBytes);
    }

    /// <summary>Catches escaping umlauts/placeholders in JSON or failing to scrub volatile values in objects.</summary>
    [TestMethod]
    public void CheckObject_SerializesUmlautsAndScrubsVolatileFields()
    {
        var id = Guid.NewGuid();
        var record = new
        {
            Id = id,
            ParentId = id,
            Label = "Prüfung abgeschlossen",
            CreatedAt = DateTimeOffset.UtcNow,
            Elapsed = TimeSpan.FromMilliseconds(137),
            ExportPath = Path.Combine(_tempDir, "export.csv"),
        };

        Golden.Check(record, scrub: true);
    }

    /// <summary>Catches a wrong due date that passes because every date was replaced without asking.</summary>
    [TestMethod]
    public void ADate_IsComparedUnlessScrubbingIsAskedFor()
    {
        File.WriteAllText(Path.Combine(_tempDir, "SampleTests.Due.verified.txt"), "due 2026-01-15");

        Assert.ThrowsExactly<GoldenMismatchException>(
            () => Golden.Check("due 2099-12-31", sourceFile: _fakeTestFile, memberName: "Due"));
        Assert.IsNotEmpty(DiffRun.Find(["x"], static _ => new DateOnly(2026, 1, 15), static _ => new DateOnly(2099, 12, 31)));
    }

    /// <summary>Catches emitting POSIX mv on Windows PowerShell or breaking accept commands on paths with spaces.</summary>
    [TestMethod]
    public void AcceptCommand_MatchesPlatformAndQuotesSpaces()
    {
        var winCommand = Golden.FormatAcceptCommand(@"C:\My Work\a.received.txt", @"C:\My Work\a.verified.txt", isWindows: true);
        var unixCommand = Golden.FormatAcceptCommand("/tmp/my work/a.received.txt", "/tmp/my work/a.verified.txt", isWindows: false);

        Assert.AreEqual(@"Move-Item -Force 'C:\My Work\a.received.txt' 'C:\My Work\a.verified.txt'", winCommand);
        Assert.AreEqual("mv '/tmp/my work/a.received.txt' '/tmp/my work/a.verified.txt'", unixCommand);
    }
}
