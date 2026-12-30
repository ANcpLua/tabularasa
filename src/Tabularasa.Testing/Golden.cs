using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Tabularasa.Testing;

/// <summary>Thrown when a golden file is missing or differs from the actual output.</summary>
public sealed class GoldenMismatchException : Exception
{
    public GoldenMismatchException()
    {
    }

    public GoldenMismatchException(string message) : base(message)
    {
    }

    public GoldenMismatchException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Compares output against a checked-in <c>*.verified.*</c> file next to the test.
/// With <c>scrub: true</c> dates, durations, GUIDs and paths are replaced first. Ask for it only when they differ from run
/// to run: a due date that is suddenly wrong would not show.
/// Never accepts a file silently; writes <c>*.received.*</c> and names the first differing line and accept command.
/// </summary>
public static class Golden
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void Check(
        string? actual,
        string? name = null,
        bool scrub = false,
        string extension = "txt",
        [CallerFilePath] string sourceFile = "",
        [CallerMemberName] string memberName = "")
    {
        var text = actual ?? "<null>";
        CheckRaw(text, name, scrub, extension, sourceFile, memberName);
    }

    public static void Check<T>(
        T value,
        string? name = null,
        bool scrub = false,
        string extension = "json",
        [CallerFilePath] string sourceFile = "",
        [CallerMemberName] string memberName = "")
    {
        var text = ValueFormat.AsIndentedJson(value);
        CheckRaw(text, name, scrub, extension, sourceFile, memberName);
    }

    internal static string NormalizeText(string text)
    {
        var withoutBom = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        var lf = withoutBom.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return lf.Length == 0 || lf[^1] == '\n' ? lf : lf + '\n';
    }

    internal static string FormatAcceptCommand(string receivedPath, string verifiedPath, bool isWindows) =>
        isWindows
            ? $"Move-Item -Force '{receivedPath.Replace("'", "''", StringComparison.Ordinal)}' '{verifiedPath.Replace("'", "''", StringComparison.Ordinal)}'"
            : $"mv '{receivedPath.Replace("'", @"'\''", StringComparison.Ordinal)}' '{verifiedPath.Replace("'", @"'\''", StringComparison.Ordinal)}'";

    private static void CheckRaw(
        string text,
        string? name,
        bool scrub,
        string extension,
        string sourceFile,
        string memberName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        var directory = Path.GetDirectoryName(sourceFile);
        if (string.IsNullOrEmpty(directory))
        {
            throw new ArgumentException($"Source file path has no directory: '{sourceFile}'.", nameof(sourceFile));
        }

        var normalized = NormalizeText(scrub ? Scrub.Volatile(text) : text);
        var ext = NormalizeExtension(extension);
        var suffix = string.IsNullOrWhiteSpace(name) ? "" : $".{SanitizeSegment(name)}";
        var stem = $"{Path.GetFileNameWithoutExtension(sourceFile)}.{SanitizeSegment(memberName)}{suffix}";
        var verifiedPath = Path.Combine(directory, $"{stem}.verified.{ext}");
        var receivedPath = Path.Combine(directory, $"{stem}.received.{ext}");

        if (!Directory.Exists(directory))
        {
            throw new GoldenMismatchException(
                $"Golden directory does not exist: '{directory}'. Expected file: '{verifiedPath}'.");
        }

        if (!File.Exists(verifiedPath))
        {
            File.WriteAllText(receivedPath, normalized, s_utf8NoBom);
            var preview = SplitLines(normalized) is [var firstLine, ..] ? firstLine : "<empty>";
            throw new GoldenMismatchException(string.Create(
                CultureInfo.InvariantCulture,
                $"""
                Golden file is missing: {Path.GetFileName(verifiedPath)}
                  expected: <file missing>
                  actual:   (line 1) {preview}
                Received written to: {receivedPath}
                Accept with:
                  {FormatAcceptCommand(receivedPath, verifiedPath, OperatingSystem.IsWindows())}
                """));
        }

        var expected = NormalizeText(File.ReadAllText(verifiedPath, Encoding.UTF8));
        if (string.Equals(expected, normalized, StringComparison.Ordinal))
        {
            if (File.Exists(receivedPath))
            {
                File.Delete(receivedPath);
            }

            return;
        }

        File.WriteAllText(receivedPath, normalized, s_utf8NoBom);
        var (lineNumber, expectedLine, actualLine) = FindFirstDifference(expected, normalized);
        var (expectedDisplay, actualDisplay) = FormatDiffLines(expectedLine, actualLine);
        throw new GoldenMismatchException(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            Golden mismatch in {Path.GetFileName(verifiedPath)} (line {lineNumber}):
              expected: {expectedDisplay}
              actual:   {actualDisplay}
            Received written to: {receivedPath}
            Accept with:
              {FormatAcceptCommand(receivedPath, verifiedPath, OperatingSystem.IsWindows())}
            """));
    }

    private static (int LineNumber, string? Expected, string? Actual) FindFirstDifference(string expected, string actual)
    {
        var expectedLines = SplitLines(expected);
        var actualLines = SplitLines(actual);
        var limit = Math.Max(expectedLines.Length, actualLines.Length);

        for (var i = 0; i < limit; i++)
        {
            var expectedLine = i < expectedLines.Length ? expectedLines[i] : null;
            var actualLine = i < actualLines.Length ? actualLines[i] : null;
            if (!string.Equals(expectedLine, actualLine, StringComparison.Ordinal))
            {
                return (i + 1, expectedLine, actualLine);
            }
        }

        return (1, expected, actual);
    }

    private static (string Expected, string Actual) FormatDiffLines(string? expectedLine, string? actualLine)
    {
        if (expectedLine is null || actualLine is null)
        {
            return (expectedLine ?? "<end of file>", actualLine ?? "<end of file>");
        }

        // Make invisible trailing whitespace obvious when the visible text looks identical.
        if (string.Equals(expectedLine.TrimEnd(), actualLine.TrimEnd(), StringComparison.Ordinal))
        {
            return (
                string.Create(CultureInfo.InvariantCulture, $"{expectedLine} (length {expectedLine.Length})"),
                string.Create(CultureInfo.InvariantCulture, $"{actualLine} (length {actualLine.Length})"));
        }

        return (expectedLine, actualLine);
    }

    private static string[] SplitLines(string normalized) => normalized.Length switch
    {
        0 => [],
        _ when normalized[^1] == '\n' => normalized[..^1].Split('\n'),
        _ => normalized.Split('\n'),
    };

    private static string NormalizeExtension(string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        var clean = SanitizeSegment(extension.Trim().TrimStart('.'));
        if (clean.Length == 0)
        {
            throw new ArgumentException("File extension must not be empty.", nameof(extension));
        }

        return clean;
    }

    private static string SanitizeSegment(string value)
    {
        // Fixed cross-platform set: Linux/macOS omit Windows-forbidden characters like ':' or '?'.
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            var invalid = ch < 32 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';
            builder.Append(invalid ? '_' : ch);
        }

        return builder.ToString().Trim();
    }
}
