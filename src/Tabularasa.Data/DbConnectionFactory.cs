using System.Data.Common;

namespace Tabularasa.Data;

/// <summary>Opens connections of any ADO.NET provider, so this project needs no package of a database vendor.</summary>
public sealed class DbConnectionFactory(
    DbProviderFactory provider,
    string connectionString,
    SqlDialect dialect,
    Func<DbException, bool> isUniqueViolation) : IDbConnectionFactory
{
    public SqlDialect Dialect => dialect;

    public bool IsUniqueViolation(DbException exception) => isUniqueViolation(exception);

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = provider.CreateConnection()
            ?? throw new InvalidOperationException($"{provider.GetType().Name} creates no connections.");
        connection.ConnectionString = connectionString;
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
