using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tabularasa.Testing;

/// <summary>Invariant text and JSON formatting shared across golden, combination and parity checks.</summary>
internal static class ValueFormat
{
    private static readonly JsonSerializerOptions s_indentedJson = CreateJsonOptions(writeIndented: true);
    private static readonly JsonSerializerOptions s_compactJson = CreateJsonOptions(writeIndented: false);

    public static string AsIndentedJson<T>(T value) => value switch
    {
        null => "null",
        Exception exception => FormatException(exception),
        _ => JsonSerializer.Serialize(value, s_indentedJson),
    };

    public static string AsCell<T>(T value) => value switch
    {
        null => "<null>",
        string text => $"\"{EscapeSingleLine(text)}\"",
        bool flag => flag ? "true" : "false",
        Enum enumValue => enumValue.ToString(),
        DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
        DateOnly dateOnly => dateOnly.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly timeOnly => timeOnly.ToString("O", CultureInfo.InvariantCulture),
        Exception exception => FormatException(exception),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        ITuple tuple => FormatTuple(tuple),
        _ => EscapeSingleLine(JsonSerializer.Serialize(value, s_compactJson)),
    };

    public static string FormatException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return $"THROWS {exception.GetType().Name}: {EscapeSingleLine(exception.Message)}";
    }

    public static string EscapeTableCell(string text) =>
        EscapeSingleLine(text).Replace("|", @"\|", StringComparison.Ordinal);

    private static string FormatTuple(ITuple tuple)
    {
        var builder = new StringBuilder("(");
        for (var i = 0; i < tuple.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(AsCell(tuple[i]));
        }

        builder.Append(')');
        return builder.ToString();
    }

    private static string EscapeSingleLine(string text) => text
        .Replace("\r\n", @"\n", StringComparison.Ordinal)
        .Replace("\n", @"\n", StringComparison.Ordinal)
        .Replace("\r", @"\r", StringComparison.Ordinal);

    private static JsonSerializerOptions CreateJsonOptions(bool writeIndented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = writeIndented,
            IncludeFields = true,
            // Keeps umlauts and scrubbed placeholders like <guid_1> readable in checked-in golden files.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
