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
        return RunAsync(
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
            // Without CommitAsync the transaction rolls back when it is disposed, after an exception as well.
            return await work(scope, cancellationToken).ConfigureAwait(false);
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
            return active.Lend();
        }

        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new DbConnectionLease(connection, transaction: null, connection.DisposeAsync);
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

    private sealed class ActiveScope(
        IDbConnectionFactory connections, DbConnection connection, DbTransaction transaction, ActiveScope? previous)
    {
        private int _lent;

        public IDbConnectionFactory Connections => connections;

        public ActiveScope? Previous => previous;

        /// <summary>A connection does one thing at a time. Two calls at once would mix up their answers.</summary>
        public DbConnectionLease Lend()
        {
            if (Interlocked.Exchange(ref _lent, 1) == 1)
            {
                throw new InvalidOperationException(
                    "Two repository calls run at the same time in one transaction. Await them one after the other, without Task.WhenAll.");
            }

            return new DbConnectionLease(connection, transaction, () =>
            {
                Volatile.Write(ref _lent, 0);
                return ValueTask.CompletedTask;
            });
        }
    }
}

/// <summary>A connection for one call: borrowed from the running transaction, or its own and closed afterwards.</summary>
public sealed class DbConnectionLease : IAsyncDisposable
{
    private readonly Func<ValueTask> _giveBack;

    internal DbConnectionLease(DbConnection connection, DbTransaction? transaction, Func<ValueTask> giveBack)
    {
        Connection = connection;
        Transaction = transaction;
        _giveBack = giveBack;
    }

    public DbConnection Connection { get; }

    public DbTransaction? Transaction { get; }

    public ValueTask DisposeAsync() => _giveBack();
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
