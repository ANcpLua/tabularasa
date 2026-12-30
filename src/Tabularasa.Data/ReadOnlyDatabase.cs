using System.Data.Common;
using Dapper;

namespace Tabularasa.Data;

/// <summary>
/// Reads from a legacy database copy without exposing any write API or implementing <see cref="IDbConnectionFactory" />.
/// Real enforcement belongs in the database (a SELECT-only user/role, or a read-only SQLite file):
/// this class asks for read-only connections where the database knows them (SQLite, PostgreSQL) and rejects non-SELECT SQL,
/// which catches accidental writes in code but cannot replace database permissions.
/// </summary>
public sealed class ReadOnlyDatabase
{
    private readonly DbConnectionFactory _connections;

    public ReadOnlyDatabase(DbProviderFactory provider, string connectionString, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connections = new DbConnectionFactory(
            provider, ReadOnly(provider, connectionString, dialect), dialect, static _ => false);
    }

    public SqlDialect Dialect => _connections.Dialect;

    public async Task<IReadOnlyList<T>> QueryAsync<T>(
        string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ReadOnlySql.Ensure(sql, Dialect);
        await using var connection = await OpenReadOnlyConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<T>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return [.. rows];
    }

    public async Task<T?> QuerySingleOrDefaultAsync<T>(
        string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ReadOnlySql.Ensure(sql, Dialect);
        await using var connection = await OpenReadOnlyConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<T>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<T?> ExecuteScalarAsync<T>(
        string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ReadOnlySql.Ensure(sql, Dialect);
        await using var connection = await OpenReadOnlyConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteScalarAsync<T>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    internal Task<DbConnection> OpenReadOnlyConnectionAsync(CancellationToken cancellationToken = default) =>
        _connections.OpenConnectionAsync(cancellationToken);

    /// <summary>
    /// Asks the database for read-only connections. It is part of the connection string, so these connections have a
    /// pool of their own and none of them comes back to code that wants to write.
    /// </summary>
    internal static string ReadOnly(DbProviderFactory provider, string connectionString, SqlDialect dialect)
    {
        var builder = provider.CreateConnectionStringBuilder()
            ?? throw new InvalidOperationException($"{provider.GetType().Name} builds no connection strings.");
        builder.ConnectionString = connectionString;
        switch (dialect)
        {
            case SqlDialect.Sqlite:
                builder["Mode"] = "ReadOnly";
                break;
            case SqlDialect.PostgreSql:
                var given = builder.TryGetValue("Options", out var options) ? $"{options} " : "";
                builder["Options"] = $"{given}-c default_transaction_read_only=on".TrimStart();
                break;
            case SqlDialect.SqlServer:
                break; // SQL Server knows no such setting: only the rights of the user protect the data there.
            default:
                throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect.");
        }

        return builder.ConnectionString;
    }
}
