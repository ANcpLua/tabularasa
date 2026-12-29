using System.Data;
using System.Data.Common;

namespace Tabularasa.Data;

/// <summary>
/// Runs multiple repository calls inside one database transaction without leaking ADO.NET into domain interfaces.
/// Call <see cref="CommitAsync" /> to save; any exception or early return rolls everything back.
/// </summary>
public sealed class DbTransactionScope
{
    private static readonly AsyncLocal<ActiveScope?> s_active = new();

    private readonly DbTransaction _transaction;
    private bool _committed;

    private DbTransactionScope(DbTransaction transaction) => _transaction = transaction;

    /// <summary>Saves every change made inside the scope. Without this call, the scope rolls back when it leaves.</summary>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_committed)
        {
            throw new InvalidOperationException("This transaction has already been committed.");
        }

        await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _committed = true;
    }

    /// <summary>Runs <paramref name="work" /> in one transaction shared by all repositories on <paramref name="connections" />.</summary>
    public static Task RunAsync(
        IDbConnectionFactory connections,
        Func<DbTransactionScope, CancellationToken, Task> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunAsync<bool>(
            connections,
            async (scope, ct) =>
            {
                await work(scope, ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <summary>Runs <paramref name="work" /> in one transaction and returns its result.</summary>
    public static async Task<T> RunAsync<T>(
        IDbConnectionFactory connections,
        Func<DbTransactionScope, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(work);

        if (FindActive(connections) is not null)
        {
            throw new InvalidOperationException("A transaction is already active on this connection factory.");
        }

        await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var scope = new DbTransactionScope(transaction);
        var previous = s_active.Value;
        s_active.Value = new ActiveScope(connections, connection, transaction, previous);
        try
        {
            var result = await work(scope, cancellationToken).ConfigureAwait(false);
            if (!scope._committed)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return result;
        }
        catch
        {
            if (!scope._committed && connection.State == ConnectionState.Open)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            s_active.Value = previous;
        }
    }

    internal static async ValueTask<DbConnectionLease> AcquireAsync(
        IDbConnectionFactory connections,
        CancellationToken cancellationToken)
    {
        if (FindActive(connections) is { } active)
        {
            return new DbConnectionLease(active.Connection, active.Transaction, ownsConnection: false);
        }

        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new DbConnectionLease(connection, transaction: null, ownsConnection: true);
    }

    private static ActiveScope? FindActive(IDbConnectionFactory connections)
    {
        for (var current = s_active.Value; current is not null; current = current.Previous)
        {
            if (ReferenceEquals(current.Connections, connections))
            {
                return current;
            }
        }

        return null;
    }

    private sealed record ActiveScope(
        IDbConnectionFactory Connections,
        DbConnection Connection,
        DbTransaction Transaction,
        ActiveScope? Previous);
}

/// <summary>Borrows the active transaction's connection, or owns a fresh one and closes it on dispose.</summary>
public sealed class DbConnectionLease : IAsyncDisposable
{
    private readonly bool _ownsConnection;

    internal DbConnectionLease(DbConnection connection, DbTransaction? transaction, bool ownsConnection)
    {
        Connection = connection;
        Transaction = transaction;
        _ownsConnection = ownsConnection;
    }

    public DbConnection Connection { get; }

    public DbTransaction? Transaction { get; }

    public ValueTask DisposeAsync() => _ownsConnection ? Connection.DisposeAsync() : ValueTask.CompletedTask;
}

/// <summary>Lets repositories join an open <see cref="DbTransactionScope" /> automatically.</summary>
public static class DbConnectionFactoryExtensions
{
    public static ValueTask<DbConnectionLease> AcquireConnectionAsync(
        this IDbConnectionFactory connections,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connections);
        return DbTransactionScope.AcquireAsync(connections, cancellationToken);
    }
}
