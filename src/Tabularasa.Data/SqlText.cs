namespace Tabularasa.Data;

/// <summary>The few pieces of SQL that differ between databases, or that are easy to get wrong.</summary>
public static class SqlText
{
    /// <summary>The end of a sorted query that returns one page. It needs the parameters @Offset and @Size.</summary>
    public static string Page(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite => "LIMIT @Size OFFSET @Offset",
        SqlDialect.SqlServer or SqlDialect.PostgreSql => "OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect."),
    };

    /// <summary>Case-insensitive pattern match. PostgreSQL's <c>LIKE</c> is case-sensitive, so it uses <c>ILIKE</c>.</summary>
    public static string Like(SqlDialect dialect) => dialect switch
    {
        SqlDialect.PostgreSql => "ILIKE",
        SqlDialect.Sqlite or SqlDialect.SqlServer => "LIKE",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect."),
    };

    /// <summary>A pattern for <c>LIKE @Text ESCAPE '\'</c> that finds the text as it was typed, with its % and _.</summary>
    public static string Contains(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var escaped = text
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal)
            .Replace("[", @"\[", StringComparison.Ordinal);
        return $"%{escaped}%";
    }
}
