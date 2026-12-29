using System.Data.Common;
using Dapper;

namespace Tabularasa.Data;

/// <summary>
/// Reads from a legacy database copy without exposing any write API or implementing <see cref="IDbConnectionFactory" />.
/// Real enforcement belongs in the database (a SELECT-only user/role, or a read-only SQLite file):
/// this class turns on session read-only mode where supported (SQLite, PostgreSQL) and rejects non-SELECT SQL,
/// which catches accidental writes in code but cannot replace database permissions.
/// </summary>
public sealed class ReadOnlyDatabase
{
    private static readonly HashSet<string> s_forbiddenKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE",
        "CREATE", "ALTER", "DROP", "TRUNCATE",
        "GRANT", "REVOKE", "DENY",
        "EXEC", "EXECUTE", "CALL",
        "SET", "PRAGMA", "ATTACH", "DETACH", "VACUUM", "COPY", "INTO",
    };

    private readonly DbProviderFactory _provider;
    private readonly string _connectionString;
    private readonly SqlDialect _dialect;

    public ReadOnlyDatabase(DbProviderFactory provider, string connectionString, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (!Enum.IsDefined(dialect))
        {
            throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect.");
        }

        _provider = provider;
        _connectionString = connectionString;
        _dialect = dialect;
    }

    public SqlDialect Dialect => _dialect;

    public async Task<IReadOnlyList<T>> QueryAsync<T>(
        string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        EnsureReadOnlySql(sql);
        await using var connection = await OpenReadOnlyConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<T>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return [.. rows];
    }

    public async Task<T?> QuerySingleOrDefaultAsync<T>(
        string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        EnsureReadOnlySql(sql);
        await using var connection = await OpenReadOnlyConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<T>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<T?> ExecuteScalarAsync<T>(
        string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        EnsureReadOnlySql(sql);
        await using var connection = await OpenReadOnlyConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteScalarAsync<T>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    internal async Task<DbConnection> OpenReadOnlyConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = _provider.CreateConnection()
            ?? throw new InvalidOperationException($"{_provider.GetType().Name} creates no connections.");
        connection.ConnectionString = _connectionString;
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var sessionGuardSql = _dialect switch
            {
                SqlDialect.Sqlite => "PRAGMA query_only = ON;",
                SqlDialect.PostgreSql => "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY;",
                // SQL Server has no session-level read-only toggle; database permissions must enforce it.
                SqlDialect.SqlServer => null,
                _ => throw new InvalidOperationException($"Unsupported SQL dialect: {_dialect}"),
            };

            if (sessionGuardSql is not null)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(sessionGuardSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static void EnsureReadOnlySql(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        string? firstKeyword = null;
        var sawSemicolon = false;
        var previousIsNamePrefix = false;
        var i = 0;

        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                i = SkipBlockComment(sql, i);
                continue;
            }

            if (sawSemicolon)
            {
                throw new InvalidOperationException("Read-only queries may contain only a single SQL statement.");
            }

            if (c == ';')
            {
                sawSemicolon = true;
                previousIsNamePrefix = false;
                i++;
                continue;
            }

            if (c == '\'' || c == '"' || c == '[')
            {
                if (firstKeyword is null)
                {
                    throw new InvalidOperationException("Read-only queries must start with SELECT or WITH.");
                }

                i = SkipQuoted(sql, i, c == '[' ? ']' : c);
                previousIsNamePrefix = false;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                {
                    i++;
                }

                var token = sql[start..i];
                if (firstKeyword is null)
                {
                    if (!token.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                        && !token.Equals("WITH", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Read-only queries must start with SELECT or WITH, not '{token}'.");
                    }

                    firstKeyword = token;
                }
                else if (!previousIsNamePrefix && s_forbiddenKeywords.Contains(token))
                {
                    throw new InvalidOperationException(
                        $"Read-only queries cannot contain '{token}'.");
                }

                previousIsNamePrefix = false;
                continue;
            }

            if (firstKeyword is null)
            {
                throw new InvalidOperationException("Read-only queries must start with SELECT or WITH.");
            }

            // After a dot stands a column and after @, : or $ a parameter: t.set and @update are names and no commands.
            previousIsNamePrefix = c is '.' or '@' or ':' or '$';
            i++;
        }

        if (firstKeyword is null)
        {
            throw new InvalidOperationException("Read-only queries must start with SELECT or WITH.");
        }
    }

    private static int SkipBlockComment(string sql, int start)
    {
        var depth = 1;
        var i = start + 2;
        while (i < sql.Length && depth > 0)
        {
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                depth++;
                i += 2;
                continue;
            }

            if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
            {
                depth--;
                i += 2;
                continue;
            }

            i++;
        }

        return i;
    }

    private static int SkipQuoted(string sql, int start, char endChar)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == endChar)
            {
                if (i + 1 < sql.Length && sql[i + 1] == endChar)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return i;
    }
}
