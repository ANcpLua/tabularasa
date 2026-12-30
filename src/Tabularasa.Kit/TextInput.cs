using System.Globalization;

namespace Tabularasa.Kit;

/// <summary>Cleans and parses legacy text without depending on the machine's culture or time zone.</summary>
public static class TextInput
{
    private static readonly string[] s_defaultDateFormats = ["yyyy-MM-dd", "d.M.yyyy"];

    private static readonly string[] s_offsetTimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mmzzz",
    ];

    private static readonly string[] s_utcTimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm'Z'",
    ];

    /// <summary>
    /// Collapses every kind of whitespace to a single ASCII space, drops control and zero-width characters,
    /// and turns empty text into <see langword="null" />.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var buffer = new char[text.Length];
        var length = 0;
        var pendingSpace = false;

        foreach (var c in text)
        {
            // Check whitespace before control characters so tabs and line breaks separate words instead of gluing them.
            if (char.IsWhiteSpace(c))
            {
                if (length > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (char.IsControl(c) || IsInvisibleFormatChar(c))
            {
                continue;
            }

            if (pendingSpace)
            {
                buffer[length++] = ' ';
                pendingSpace = false;
            }

            buffer[length++] = c;
        }

        return length == 0 ? null : new string(buffer, 0, length);
    }

    /// <summary>
    /// Parses an unambiguous decimal such as <c>1.234,56</c> or <c>1234.56</c>.
    /// Ambiguous inputs like <c>1.234</c> fail instead of guessing; use <see cref="ParseDecimalGerman" /> or
    /// <see cref="ParseDecimalInvariant" /> when the source format is known.
    /// </summary>
    public static Result<decimal> ParseDecimal(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (!SplitSign(cleaned, out var isNegative, out var body))
        {
            return InvalidNumber(field, cleaned);
        }

        CountSeparators(body, out var dots, out var commas, out var lastDot, out var lastComma);

        if (dots == 0 && commas == 0)
        {
            return ParseInvariantDecimal(isNegative, body, field, cleaned);
        }

        if (dots > 0 && commas > 0)
        {
            return lastComma > lastDot
                ? ParseWithSeparators(isNegative, body, groupSeparator: '.', decimalSeparator: ',', field, cleaned)
                : ParseWithSeparators(isNegative, body, groupSeparator: ',', decimalSeparator: '.', field, cleaned);
        }

        if (dots >= 2)
        {
            return ParseWithSeparators(isNegative, body, groupSeparator: '.', decimalSeparator: ',', field, cleaned);
        }

        if (commas >= 2)
        {
            return ParseWithSeparators(isNegative, body, groupSeparator: ',', decimalSeparator: '.', field, cleaned);
        }

        var separatorIndex = dots == 1 ? lastDot : lastComma;
        var left = body[..separatorIndex];
        var right = body[(separatorIndex + 1)..];
        if (IsAmbiguousSingleSeparator(left, right))
        {
            return Result.FieldError(
                field,
                $"'{cleaned}' is ambiguous. Specify ParseDecimalGerman or ParseDecimalInvariant.");
        }

        return dots == 1
            ? ParseWithSeparators(isNegative, body, groupSeparator: ',', decimalSeparator: '.', field, cleaned)
            : ParseWithSeparators(isNegative, body, groupSeparator: '.', decimalSeparator: ',', field, cleaned);
    }

    /// <summary>Parses a German-formatted decimal (<c>.</c> thousands, <c>,</c> decimal), e.g. <c>1.234</c> = 1234.</summary>
    public static Result<decimal> ParseDecimalGerman(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (!SplitSign(cleaned, out var isNegative, out var body))
        {
            return InvalidNumber(field, cleaned);
        }

        return ParseWithSeparators(isNegative, body, groupSeparator: '.', decimalSeparator: ',', field, cleaned);
    }

    /// <summary>Parses an invariant/English decimal (<c>,</c> thousands, <c>.</c> decimal), e.g. <c>1.234</c> = 1.234.</summary>
    public static Result<decimal> ParseDecimalInvariant(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (!SplitSign(cleaned, out var isNegative, out var body))
        {
            return InvalidNumber(field, cleaned);
        }

        return ParseWithSeparators(isNegative, body, groupSeparator: ',', decimalSeparator: '.', field, cleaned);
    }

    /// <summary>Parses a plain 32-bit integer (optional sign and ASCII digits only; rejects grouped formats like <c>1.234</c>).</summary>
    public static Result<int> ParseInt(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (!SplitSign(cleaned, out _, out var body) || !AllAsciiDigits(body))
        {
            return InvalidNumber(field, cleaned);
        }

        return int.TryParse(cleaned, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : InvalidNumber(field, cleaned);
    }

    /// <summary>Parses a plain 64-bit integer (optional sign and ASCII digits only; rejects grouped formats like <c>1.234</c>).</summary>
    public static Result<long> ParseLong(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (!SplitSign(cleaned, out _, out var body) || !AllAsciiDigits(body))
        {
            return InvalidNumber(field, cleaned);
        }

        return long.TryParse(cleaned, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : InvalidNumber(field, cleaned);
    }

    /// <summary>
    /// Parses an unambiguous calendar date: ISO (<c>2026-12-31</c>) or German dot format (<c>31.12.2026</c>).
    /// Slash dates like <c>01/02/2026</c> and 2-digit years fail unless an explicit format is passed.
    /// </summary>
    public static Result<DateOnly> ParseDate(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (DateOnly.TryParseExact(
            cleaned, s_defaultDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return Result.FieldError(field, $"'{cleaned}' is not a valid date (use yyyy-MM-dd or dd.MM.yyyy).");
    }

    /// <summary>Parses a calendar date with an explicit format string (e.g. <c>dd/MM/yyyy</c> or <c>yyyyMMdd</c>).</summary>
    public static Result<DateOnly> ParseDateExact(string? text, string format, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (DateOnly.TryParseExact(cleaned, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return Result.FieldError(field, $"'{cleaned}' does not match date format '{format}'.");
    }

    /// <summary>
    /// Parses an ISO 8601 timestamp that carries an explicit offset (<c>+01:00</c>) or <c>Z</c>.
    /// Timestamps without an offset fail so the machine's local time zone never alters the result.
    /// </summary>
    public static Result<DateTimeOffset> ParseDateTimeOffset(string? text, string field = "value")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Clean(text) is not { } cleaned)
        {
            return Result.FieldError(field, $"{field} is required.");
        }

        if (DateTimeOffset.TryParseExact(
            cleaned, s_offsetTimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
        {
            return withOffset;
        }

        if (DateTimeOffset.TryParseExact(
            cleaned, s_utcTimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc))
        {
            return utc;
        }

        return Result.FieldError(
            field,
            $"'{cleaned}' is not a valid ISO 8601 timestamp with an explicit offset (Z or +HH:mm).");
    }

    // Byte order mark, zero-width characters, soft hyphen, and the marks that turn the reading direction.
    private static bool IsInvisibleFormatChar(char c) => char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    private static bool SplitSign(string cleaned, out bool isNegative, out ReadOnlySpan<char> body)
    {
        var span = cleaned.AsSpan();
        isNegative = false;
        if (span[0] is '+' or '-')
        {
            isNegative = span[0] == '-';
            span = span[1..];
        }

        body = span;
        return !body.IsEmpty && char.IsAsciiDigit(body[0]) && char.IsAsciiDigit(body[^1]);
    }

    private static void CountSeparators(
        ReadOnlySpan<char> body, out int dots, out int commas, out int lastDot, out int lastComma)
    {
        dots = 0;
        commas = 0;
        lastDot = -1;
        lastComma = -1;
        for (var i = 0; i < body.Length; i++)
        {
            switch (body[i])
            {
                case '.':
                    dots++;
                    lastDot = i;
                    break;
                case ',':
                    commas++;
                    lastComma = i;
                    break;
            }
        }
    }

    private static bool IsAmbiguousSingleSeparator(ReadOnlySpan<char> left, ReadOnlySpan<char> right) =>
        left.Length is >= 1 and <= 3
        && left[0] != '0'
        && right.Length == 3
        && AllAsciiDigits(left)
        && AllAsciiDigits(right);

    private static Result<decimal> ParseWithSeparators(
        bool isNegative,
        ReadOnlySpan<char> body,
        char groupSeparator,
        char decimalSeparator,
        string field,
        string original)
    {
        var decimalIndex = body.IndexOf(decimalSeparator);
        ReadOnlySpan<char> integerPart;
        ReadOnlySpan<char> fractionPart;
        if (decimalIndex < 0)
        {
            integerPart = body;
            fractionPart = ReadOnlySpan<char>.Empty;
        }
        else
        {
            integerPart = body[..decimalIndex];
            fractionPart = body[(decimalIndex + 1)..];
            if (fractionPart.IsEmpty || !AllAsciiDigits(fractionPart))
            {
                return InvalidNumber(field, original);
            }
        }

        if (!IsValidIntegerPart(integerPart, groupSeparator))
        {
            return InvalidNumber(field, original);
        }

        var normalizedLength = (isNegative ? 1 : 0) + integerPart.Length + (fractionPart.IsEmpty ? 0 : 1 + fractionPart.Length);
        var buffer = new char[normalizedLength];
        var pos = 0;
        if (isNegative)
        {
            buffer[pos++] = '-';
        }

        foreach (var c in integerPart)
        {
            if (c != groupSeparator)
            {
                buffer[pos++] = c;
            }
        }

        if (!fractionPart.IsEmpty)
        {
            buffer[pos++] = '.';
            fractionPart.CopyTo(buffer.AsSpan(pos));
            pos += fractionPart.Length;
        }

        return ParseInvariantDecimal(isNegative: false, buffer.AsSpan(0, pos), field, original);
    }

    private static Result<decimal> ParseInvariantDecimal(
        bool isNegative, ReadOnlySpan<char> normalized, string field, string original)
    {
        if (isNegative)
        {
            var signed = new char[normalized.Length + 1];
            signed[0] = '-';
            normalized.CopyTo(signed.AsSpan(1));
            normalized = signed;
        }

        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return decimal.TryParse(normalized, style, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : InvalidNumber(field, original);
    }

    private static bool IsValidIntegerPart(ReadOnlySpan<char> part, char groupSeparator)
    {
        if (part.IsEmpty)
        {
            return false;
        }

        var firstSep = part.IndexOf(groupSeparator);
        if (firstSep < 0)
        {
            return AllAsciiDigits(part);
        }

        // Valid thousands grouping: 1-3 leading digits not starting with '0', then exact 3-digit groups.
        var firstGroup = part[..firstSep];
        if (firstGroup.Length is < 1 or > 3 || firstGroup[0] == '0' || !AllAsciiDigits(firstGroup))
        {
            return false;
        }

        var remaining = part[(firstSep + 1)..];
        while (!remaining.IsEmpty)
        {
            var nextSep = remaining.IndexOf(groupSeparator);
            var group = nextSep < 0 ? remaining : remaining[..nextSep];
            if (group.Length != 3 || !AllAsciiDigits(group))
            {
                return false;
            }

            if (nextSep < 0)
            {
                return true;
            }

            remaining = remaining[(nextSep + 1)..];
        }

        return false;
    }

    private static bool AllAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        foreach (var c in span)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static AppError InvalidNumber(string field, string value) =>
        Result.FieldError(field, $"'{value}' is not a valid number.");
}
