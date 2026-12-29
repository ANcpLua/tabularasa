using System.Data.Common;

namespace Tabularasa.Data;

/// <summary>The one place that knows which database runs. Repositories ask it and name no vendor.</summary>
public interface IDbConnectionFactory
{
    SqlDialect Dialect { get; }

    Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether the database refused a row because its key or unique column is taken.</summary>
    bool IsUniqueViolation(DbException exception);
}
