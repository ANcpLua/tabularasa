using System.Data.Common;

namespace Tabularasa.Data;

/// <summary>
/// Runs multiple repository calls inside one database transaction without leaking ADO.NET into domain interfaces.
/// Call <see cref="CommitAsync" /> to save; any exception or early return rolls everything back.
/// </summary>
public sealed class DbTransactionScope
{
    private static readonly AsyncLocal<ActiveScope?> s_active = new();

    private readonly ActiveScope _active;

    private DbTransactionScope(ActiveScope active) => _active = active;

    /// <summary>Saves every change made inside the scope. Without this call, the scope rolls back when it leaves.</summary>
    public Task CommitAsync(CancellationToken cancellationToken = default) => _active.CommitAsync(cancellationToken);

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

        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        DbTransaction? transaction = null;
        ActiveScope? active = null;
        var rollbackAttempted = false;
        var transactionDisposed = false;
        var connectionDisposed = false;
        try
        {
            transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var previous = s_active.Value;
            active = new ActiveScope(connections, connection, transaction, previous);
            var scope = new DbTransactionScope(active);
            s_active.Value = active;
            T result;
            try
            {
                result = await work(scope, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                s_active.Value = previous;
                active.Close();
            }

            if (!active.IsCommitted)
            {
                rollbackAttempted = true;
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            transactionDisposed = true;
            await transaction.DisposeAsync().ConfigureAwait(false);
            connectionDisposed = true;
            await connection.DisposeAsync().ConfigureAwait(false);
            return result;
        }
        catch
        {
            if (transaction is not null && !rollbackAttempted && active is { IsCommitted: false })
            {
                await CleanUpAsync(static t => new ValueTask(t.RollbackAsync(CancellationToken.None)), transaction)
                    .ConfigureAwait(false);
            }

            if (transaction is not null && !transactionDisposed)
            {
                await CleanUpAsync(static t => t.DisposeAsync(), transaction).ConfigureAwait(false);
            }

            if (!connectionDisposed)
            {
                await CleanUpAsync(static c => c.DisposeAsync(), connection).ConfigureAwait(false);
            }

            throw;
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

    /// <summary>Tidies up after a failure. When cleanup fails too, the original failure stays visible.</summary>
    private static async Task CleanUpAsync<TState>(Func<TState, ValueTask> cleanUp, TState state)
    {
        try
        {
            await cleanUp(state).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or ObjectDisposedException)
        {
            // The caller is already unwinding the original failure.
        }
    }

    private sealed class ActiveScope(
        IDbConnectionFactory connections, DbConnection connection, DbTransaction transaction, ActiveScope? previous)
    {
        private const int StateIdle = 0;
        private const int StateLent = 1;
        private const int StateCommitting = 2;
        private const int StateCommitted = 3;
        private const int StateClosed = 4;

        private int _state;

        public IDbConnectionFactory Connections => connections;

        public ActiveScope? Previous => previous;

        public bool IsCommitted => Volatile.Read(ref _state) == StateCommitted;

        /// <summary>A connection does one thing at a time. Two calls at once would mix up their answers.</summary>
        public DbConnectionLease Lend()
        {
            var previousState = Interlocked.CompareExchange(ref _state, StateLent, StateIdle);
            if (previousState == StateLent)
            {
                throw new InvalidOperationException(
                    "Two repository calls run at the same time in one transaction. Await them one after the other, without Task.WhenAll.");
            }

            if (previousState is StateCommitting or StateCommitted)
            {
                throw new InvalidOperationException(
                    "This transaction has already been committed. Start a new DbTransactionScope for further work.");
            }

            if (previousState != StateIdle)
            {
                throw new InvalidOperationException("This transaction scope has already ended.");
            }

            return new DbConnectionLease(connection, transaction, () =>
            {
                Interlocked.CompareExchange(ref _state, StateIdle, StateLent);
                return ValueTask.CompletedTask;
            });
        }

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            var previousState = Interlocked.CompareExchange(ref _state, StateCommitting, StateIdle);
            if (previousState == StateLent)
            {
                throw new InvalidOperationException(
                    "Cannot commit while a repository call is still using this transaction.");
            }

            if (previousState is StateCommitting or StateCommitted)
            {
                throw new InvalidOperationException("This transaction has already been committed.");
            }

            if (previousState != StateIdle)
            {
                throw new InvalidOperationException("This transaction scope has already ended.");
            }

            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _state, StateCommitted);
            }
            catch
            {
                Interlocked.CompareExchange(ref _state, StateIdle, StateCommitting);
                throw;
            }
        }

        public void Close()
        {
            if (Volatile.Read(ref _state) != StateCommitted)
            {
                Volatile.Write(ref _state, StateClosed);
            }
        }
    }
}

/// <summary>A connection for one call: borrowed from the running transaction, or its own and closed afterwards.</summary>
public sealed class DbConnectionLease : IAsyncDisposable
{
    private readonly Func<ValueTask> _giveBack;
    private int _disposed;

    internal DbConnectionLease(DbConnection connection, DbTransaction? transaction, Func<ValueTask> giveBack)
    {
        Connection = connection;
        Transaction = transaction;
        _giveBack = giveBack;
    }

    public DbConnection Connection { get; }

    public DbTransaction? Transaction { get; }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? _giveBack() : ValueTask.CompletedTask;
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
