using System.Globalization;
using System.Text.RegularExpressions;

namespace Tabularasa.Testing;

/// <summary>
/// Replaces volatile values (paths, GUIDs, dates and durations) with numbered placeholders.
/// Equal values keep the same placeholder within one pass so relationships stay visible.
/// </summary>
public static partial class Scrub
{
    private const string EmptyGuid = "00000000-0000-0000-0000-000000000000";

    private const string StaticPathPattern =
        @"(?<![A-Za-z0-9_])[A-Za-z]:(?:\\\\|\\|/)[^\s""'<>|,*?:]+" +
        @"|(?<![A-Za-z0-9_:\\/])(?:\\\\\\\\|\\\\)[A-Za-z0-9._-]+(?:\\\\|\\)[A-Za-z0-9._$-]+(?:(?:\\\\|\\)[^\s""'<>|,*?:]+)*" +
        @"|(?<![A-Za-z0-9_./\\])/(?:Users|home|tmp|var|private|opt|etc|mnt|srv|root|Volumes|Library|System|Applications|usr|bin|sbin|proc|run|dev)/[^\s""'<>|,*?:]+";

    private static readonly char[] s_trailingPathPunctuation = ['.', ',', ';', ')', ']', '}'];

    public static string Volatile(string text) => Volatile(text, extraRoots: null);

    internal static string Volatile(string text, IEnumerable<string>? extraRoots)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return text;
        }

        // Order matters: paths before GUIDs/dates (a temp path can contain both), dates before durations (timestamps contain HH:MM:SS).
        var scrubbed = ReplacePaths(text, extraRoots);
        scrubbed = ReplaceGuids(scrubbed);
        scrubbed = ReplaceDates(scrubbed);
        scrubbed = ReplaceDurations(scrubbed);
        return scrubbed;
    }

    private static string ReplacePaths(string text, IEnumerable<string>? extraRoots)
    {
        var regex = BuildPathRegex(extraRoots);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        return regex.Replace(text, match =>
        {
            var raw = match.Value;
            var core = raw.TrimEnd(s_trailingPathPunctuation);
            if (core.Length == 0)
            {
                return raw;
            }

            var trailing = raw[core.Length..];
            var key = NormalizePathKey(core);
            var placeholder = GetOrAdd(map, key, "path");
            return placeholder + trailing;
        });
    }

    private static string NormalizePathKey(string path) => path switch
    {
        _ when path.StartsWith(@"\\\\", StringComparison.Ordinal) =>
            path.Replace(@"\\", "/", StringComparison.Ordinal).Replace('\\', '/'),
        _ when path.StartsWith(@"\\", StringComparison.Ordinal) =>
            "//" + path[2..].Replace('\\', '/'),
        _ => path.Replace(@"\\", "/", StringComparison.Ordinal).Replace('\\', '/'),
    };

    private static Regex BuildPathRegex(IEnumerable<string>? extraRoots)
    {
        List<string>? extraPatterns = null;
        var roots = GetRuntimeRoots(extraRoots)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(static root => root.Length);

        foreach (var root in roots)
        {
            var hasWhitespace = root.Any(char.IsWhiteSpace);
            if (root.Length <= 3 || (!hasWhitespace && StaticPathRegex().IsMatch(root)))
            {
                continue;
            }

            extraPatterns ??= [];
            extraPatterns.Add(BuildRootPattern(root));
        }

        if (extraPatterns is null)
        {
            return StaticPathRegex();
        }

        return new Regex($"{string.Join('|', extraPatterns)}|{StaticPathPattern}", RegexOptions.CultureInvariant);
    }

    private static string BuildRootPattern(string root)
    {
        var normalized = root.Replace('\\', '/');
        var segments = normalized.Split('/');
        var body = string.Join(@"(?:\\\\|\\|/)", segments.Select(Regex.Escape));
        return $@"(?<![A-Za-z0-9_./\\]){body}(?:(?:\\\\|\\|/)[^\s""'<>|,*?:]*|(?![A-Za-z0-9_.-]))";
    }

    private static IEnumerable<string> GetRuntimeRoots(IEnumerable<string>? extraRoots)
    {
        string[] builtIn =
        [
            Path.GetTempPath(),
            Environment.CurrentDirectory,
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ];

        var all = extraRoots is null ? builtIn : builtIn.Concat(extraRoots);
        foreach (var candidate in all)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            yield return candidate.TrimEnd('/', '\\');
        }
    }

    private static string ReplaceGuids(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return GuidRegex().Replace(text, match =>
        {
            if (string.Equals(match.Value, EmptyGuid, StringComparison.Ordinal))
            {
                return match.Value;
            }

            return GetOrAdd(map, match.Value, "guid");
        });
    }

    private static string ReplaceDates(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        return DateRegex().Replace(text, match => GetOrAdd(map, match.Value, "date"));
    }

    private static string ReplaceDurations(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        return DurationRegex().Replace(text, match => GetOrAdd(map, match.Value, "duration"));
    }

    private static string GetOrAdd(Dictionary<string, string> map, string key, string kind)
    {
        if (map.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var placeholder = string.Create(CultureInfo.InvariantCulture, $"<{kind}_{map.Count + 1}>");
        map[key] = placeholder;
        return placeholder;
    }

    [GeneratedRegex(StaticPathPattern, RegexOptions.CultureInvariant)]
    private static partial Regex StaticPathRegex();

    [GeneratedRegex(
        @"(?<![0-9a-fA-F])[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(?![0-9a-fA-F])",
        RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    [GeneratedRegex(
        @"(?<![0-9A-Za-z])(?:19|20)\d{2}-(?:0[1-9]|1[0-2])-(?:0[1-9]|[12]\d|3[01])(?:[T ](?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?(?:Z| ?[+-](?:[01]\d|2[0-3]):?[0-5]\d)?)?(?![0-9A-Za-z])" +
        @"|(?<![0-9.])(?:0[1-9]|[12]\d|3[01])\.(?:0[1-9]|1[0-2])\.(?:19|20)\d{2}(?: (?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?)?(?![0-9.])" +
        @"|(?<![0-9/])(?:0?[1-9]|1[0-2])/(?:0?[1-9]|[12]\d|3[01])/(?:19|20)\d{2}(?: (?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?(?: [AP]M)?(?: [+-](?:[01]\d|2[0-3]):[0-5]\d)?)?(?![0-9/])",
        RegexOptions.CultureInvariant)]
    private static partial Regex DateRegex();

    [GeneratedRegex(
        @"(?<![0-9A-Za-z:.])-?(?:\d+\.)?\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?![0-9A-Za-z:.])" +
        @"|(?<![0-9A-Za-z.])\d+(?:[.,]\d+)?(?: ?(?:ms|µs|us|ns|secs?|seconds?|mins?|minutes?)|s)(?![0-9A-Za-z])",
        RegexOptions.CultureInvariant)]
    private static partial Regex DurationRegex();
}
