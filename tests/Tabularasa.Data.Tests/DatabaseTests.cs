using System.Data.Common;
using Dapper;
using Microsoft.Data.Sqlite;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Data.Tests;

/// <summary>Migrations, transactions and the read-only access, with work items as the example.</summary>
public abstract class DatabaseTests : DatabaseTestBase
{
    private WorkItemRepository Repository => new(Database.Factory);

    [TestMethod]
    public async Task MigrationRunnerIsIdempotentAndAppliesOnce()
    {
        var migrationsDir = FindRepoPath("sql", "migrations");

        var firstRun = await Runner.ApplyMigrationsAsync(migrationsDir, TestContext.CancellationToken);
        var secondRun = await Runner.ApplyMigrationsAsync(migrationsDir, TestContext.CancellationToken);

        Assert.AreSequenceEqual(FileNames(migrationsDir), firstRun);
        Assert.IsEmpty(secondRun);
    }

    [TestMethod]
    public async Task MigrationRunnerDetectsTamperedMigration()
    {
        var localMigrations = Path.Combine(TempDir, "migrations");
        Directory.CreateDirectory(localMigrations);
        var file = Path.Combine(localMigrations, "001_init.sql");
        File.Copy(Path.Combine(FindRepoPath("sql", "migrations"), "001_init.sql"), file);

        await Runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);
        await File.AppendAllTextAsync(file, "\n-- tampered\n", TestContext.CancellationToken);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));
        Assert.Contains("001_init.sql", ex.Message);
    }

    [TestMethod]
    public async Task MigrationRunnerRollsBackFailedMigrationWithoutRecordingIt()
    {
        var localMigrations = Path.Combine(TempDir, "migrations");
        Directory.CreateDirectory(localMigrations);
        File.Copy(
            Path.Combine(FindRepoPath("sql", "migrations"), "001_init.sql"),
            Path.Combine(localMigrations, "001_init.sql"));
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "002_broken.sql"),
            "CREATE TABLE partial_ok (id INT); THIS IS NOT VALID SQL;",
            TestContext.CancellationToken);

        var ex = await Assert.ThrowsAsync<DbException>(
            () => Runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));
        Assert.IsInstanceOfType(ex, Database.ExpectedDbExceptionType);

        // Fix the broken migration and confirm it now runs cleanly because the failed attempt rolled back.
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "002_broken.sql"),
            "CREATE TABLE partial_ok (id INT NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);

        var retry = await Runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);
        Assert.AreSequenceEqual(["002_broken.sql"], retry);
    }

    // Bug caught: applying a backfilled migration inserted before an already-applied number, or half-applying later files first.
    [TestMethod]
    public async Task MigrationRunner_RejectsOutOfOrderMigrationInsertedInMiddle()
    {
        var localMigrations = Path.Combine(TempDir, "migrations");
        Directory.CreateDirectory(localMigrations);
        File.Copy(
            Path.Combine(FindRepoPath("sql", "migrations"), "001_init.sql"),
            Path.Combine(localMigrations, "001_init.sql"));
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "003_notes.sql"),
            "CREATE TABLE notes (id VARCHAR(36) NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);

        await Runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);

        // Backfill 002 in the middle AND add 004 at the end: neither may run.
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "002_late.sql"),
            "CREATE TABLE late_table (id INT NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "004_after.sql"),
            "CREATE TABLE after_table (id INT NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));
        Assert.Contains("002_late.sql", ex.Message);
        Assert.Contains("003_notes.sql", ex.Message);

        await using var conn = await Database.Factory.OpenConnectionAsync(TestContext.CancellationToken);
        var recorded = (await conn.QueryAsync<string>(
            new CommandDefinition("SELECT name FROM schema_migrations ORDER BY name", cancellationToken: TestContext.CancellationToken)))
            .ToArray();
        Assert.AreSequenceEqual(["001_init.sql", "003_notes.sql"], recorded);
    }

    // Bug caught: two parallel startups racing on schema_migrations creation or both applying migrations / crashing with busy or duplicate table.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task MigrationRunner_SerializesConcurrentStartsSoOnlyOneApplies()
    {
        var migrationsDir = FindRepoPath("sql", "migrations");
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var runner = new SqlMigrationRunner(Database.Factory, Database.Dialect);
            await startGate.Task;
            return await runner.ApplyMigrationsAsync(migrationsDir, TestContext.CancellationToken);
        }, TestContext.CancellationToken)).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        var winners = results.Where(static r => r.Count > 0).ToArray();
        var waiters = results.Where(static r => r.Count == 0).ToArray();
        Assert.HasCount(1, winners);
        Assert.HasCount(3, waiters);
        Assert.AreSequenceEqual(FileNames(migrationsDir), winners[0]);
    }

    [TestMethod]
    public async Task SeedIsIdempotentAndPopulatesReadableItems()
    {
        await MigrateAsync();
        var seedDir = FindRepoPath("sql", "seed");

        await Runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);
        await Runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);

        var openItems = (await SearchAsync(new WorkItemFilter(WorkItemStatus.Open))).Items;
        var doneItems = (await SearchAsync(new WorkItemFilter(WorkItemStatus.Done))).Items;

        Assert.AreSequenceEqual(["US-001"], openItems.Select(static item => item.Code));
        Assert.AreSequenceEqual(["US-002"], doneItems.Select(static item => item.Code));
    }

    // Bug caught: two concurrent Development startups with SeedAtStart colliding on SQLITE_BUSY or racing on INSERT WHERE NOT EXISTS.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task Seed_SerializesConcurrentStartsWithoutCollision()
    {
        await MigrateAsync();
        var seedDir = FindRepoPath("sql", "seed");
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            var runner = new SqlMigrationRunner(Database.Factory, Database.Dialect);
            await startGate.Task;
            return await runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);
        }, TestContext.CancellationToken)).ToArray();

        startGate.SetResult();
        var counts = await Task.WhenAll(tasks);

        foreach (var count in counts)
        {
            Assert.AreEqual(1, count);
        }

        Assert.AreEqual(2L, (await SearchAsync(new WorkItemFilter())).TotalCount);
    }

    // Bug caught: a repository opening its own connection instead of joining the active DbTransactionScope, leaving step 1 committed on abort.
    [TestMethod]
    public async Task TransactionScope_RollsBackBothRepositoriesWhenAbortedInTheMiddle()
    {
        await MigrateAsync();
        var notes = await CreateNoteRepositoryAsync();
        var item = WorkItem.Create("US-TX-1", "Atomarer Schritt", DateTimeOffset.UnixEpoch);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            DbTransactionScope.RunAsync(Database.Factory, async (_, ct) =>
            {
                Assert.IsTrue(await Repository.TryAddAsync(item, ct));
                await notes.AddAsync(item.Id, "first note", ct);
                throw new InvalidOperationException("Simulated failure halfway through");
            }, TestContext.CancellationToken));

        Assert.IsNull(await Repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.IsEmpty(await notes.ListForAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: auto-committing when a service returns an expected Result<T>.Failure without throwing.
    [TestMethod]
    public async Task TransactionScope_RollsBackOnEarlyReturnWithoutCommit()
    {
        await MigrateAsync();
        var notes = await CreateNoteRepositoryAsync();
        var item = WorkItem.Create("US-TX-2", "Early return", DateTimeOffset.UnixEpoch);

        var result = await DbTransactionScope.RunAsync<Result<WorkItem>>(Database.Factory, async (_, ct) =>
        {
            Assert.IsTrue(await Repository.TryAddAsync(item, ct));
            await notes.AddAsync(item.Id, "pending note", ct);
            return AppError.Conflict("step2.failed", "Second step declined.");
        }, TestContext.CancellationToken);

        Assert.IsInstanceOfType<Result<WorkItem>.Failure>(result);
        Assert.IsNull(await Repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.IsEmpty(await notes.ListForAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: failing to commit or share the transaction across both repositories on the happy path.
    [TestMethod]
    public async Task TransactionScope_CommitsBothRepositoriesTogether()
    {
        await MigrateAsync();
        var notes = await CreateNoteRepositoryAsync();
        var item = WorkItem.Create("US-TX-3", "Committed pair", DateTimeOffset.UnixEpoch);

        await DbTransactionScope.RunAsync(Database.Factory, async (tx, ct) =>
        {
            Assert.IsTrue(await Repository.TryAddAsync(item, ct));
            await notes.AddAsync(item.Id, "saved together", ct);
            await tx.CommitAsync(ct);
        }, TestContext.CancellationToken);

        Assert.AreEqual(item, await Repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.AreSequenceEqual(["saved together"], await notes.ListForAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: nested DbTransactionScope silently opening a second independent connection on the same factory.
    [TestMethod]
    public async Task TransactionScope_RejectsNestedScopeOnSameFactory()
    {
        await MigrateAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            DbTransactionScope.RunAsync(Database.Factory, async (_, ct) =>
                await DbTransactionScope.RunAsync(Database.Factory, static (_, _) => Task.CompletedTask, ct),
                TestContext.CancellationToken));
    }

    // Bug caught: two calls on one connection at once, which mixed up their answers or crashed inside the driver.
    [TestMethod]
    public async Task TransactionScope_SaysSoWhenTwoCallsRunAtOnce()
    {
        await MigrateAsync();

        await DbTransactionScope.RunAsync(Database.Factory, async (_, ct) =>
        {
            await using var first = await Database.Factory.AcquireConnectionAsync(ct);
            var second = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await Repository.GetByCodeAsync("US-1", ct));
            Assert.Contains("one after the other", second.Message);
        }, TestContext.CancellationToken);
    }

    // Bug caught: disposing an already-returned lease twice clears the lock of a subsequent active lease.
    [TestMethod]
    public async Task TransactionScope_DisposingALeaseTwiceDoesNotReleaseTheNextLease()
    {
        await MigrateAsync();

        await DbTransactionScope.RunAsync(Database.Factory, async (_, ct) =>
        {
            var first = await Database.Factory.AcquireConnectionAsync(ct);
            await first.DisposeAsync();

            await using var second = await Database.Factory.AcquireConnectionAsync(ct);
            await first.DisposeAsync(); // must be a no-op, not clear second's lock

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await Database.Factory.AcquireConnectionAsync(ct));
        }, TestContext.CancellationToken);
    }

    // Bug caught: calling CommitAsync while a lease is open, or issuing further queries after CommitAsync in the same scope.
    [TestMethod]
    public async Task TransactionScope_RejectsCommitWhileLeaseIsActive_AndUseAfterCommit()
    {
        await MigrateAsync();

        await DbTransactionScope.RunAsync(Database.Factory, async (tx, ct) =>
        {
            await using (var _ = await Database.Factory.AcquireConnectionAsync(ct))
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => tx.CommitAsync(ct));
            }

            await tx.CommitAsync(ct);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await Repository.GetByCodeAsync("US-1", ct));
        }, TestContext.CancellationToken);
    }

    // Bug caught: ReadOnlyDatabase allowing write SQL, stacked queries, writable CTEs, or falsely blocking harmless literals/comments.
    [TestMethod]
    public async Task ReadOnlyDatabase_ReadsRowsAndRefusesWriteQueries()
    {
        await MigrateAsync();
        await Runner.ApplySeedScriptsAsync(FindRepoPath("sql", "seed"), TestContext.CancellationToken);
        var readOnly = new ReadOnlyDatabase(Database.Provider, Database.ConnectionString, Database.Dialect);

        var codes = await readOnly.QueryAsync<string>(
            """
            -- Legitimate SELECT containing words like 'DELETE' inside a string literal and a trailing semicolon.
            WITH open_only AS (
                SELECT code FROM work_items WHERE status = @Status AND title <> 'DELETE'
            )
            SELECT code FROM open_only;
            """,
            new { Status = "Open" },
            TestContext.CancellationToken);
        Assert.AreSequenceEqual(["US-001"], codes);

        var single = await readOnly.QuerySingleOrDefaultAsync<string>(
            "SELECT code FROM work_items WHERE code = @Code", new { Code = "US-002" }, TestContext.CancellationToken);
        Assert.AreEqual("US-002", single);

        var count = await readOnly.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM work_items", cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(2L, count);

        var renamed = await readOnly.QuerySingleOrDefaultAsync<string>(
            "SELECT REPLACE(code, 'US', 'X') FROM work_items WHERE code = @Update",
            new { Update = "US-002" }, TestContext.CancellationToken);
        Assert.AreEqual("X-002", renamed, "REPLACE() is a function and @Update a name");

        string[] forbiddenQueries =
        [
            "DELETE FROM work_items",
            "INSERT INTO work_items (id, code, title, status, created_utc, version) VALUES ('x', 'x', 'x', 'Open', '2026-01-01T00:00:00Z', 1)",
            "UPDATE work_items SET title = 'hacked'",
            "DROP TABLE work_items",
            "SELECT COUNT(*) FROM work_items; DELETE FROM work_items",
            "WITH gone AS (DELETE FROM work_items RETURNING id) SELECT id FROM gone",
            "PRAGMA query_only = OFF",
            "SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE",
            "SELECT id INTO temp_copy FROM work_items",
        ];

        foreach (var badSql in forbiddenQueries)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => readOnly.QueryAsync<string>(badSql, cancellationToken: TestContext.CancellationToken),
                $"Expected read-only guard to reject: {badSql}");
        }

        Assert.AreEqual(2L, await readOnly.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM work_items", cancellationToken: TestContext.CancellationToken));
    }

    // Bug caught: a connection string without the read-only setting (SQLite Mode=ReadOnly / PostgreSQL default_transaction_read_only) or poisoning the connection pool.
    [TestMethod]
    public async Task ReadOnlyDatabase_EnforcesSessionReadOnlyInDatabaseWithoutPoisoningPool()
    {
        await MigrateAsync();
        await Runner.ApplySeedScriptsAsync(FindRepoPath("sql", "seed"), TestContext.CancellationToken);
        var readOnly = new ReadOnlyDatabase(Database.Provider, Database.ConnectionString, Database.Dialect);

        if (Database.Dialect is SqlDialect.Sqlite or SqlDialect.PostgreSql)
        {
            await using var rawConn = await readOnly.OpenReadOnlyConnectionAsync(TestContext.CancellationToken);
            var ex = await Assert.ThrowsAsync<DbException>(() => rawConn.ExecuteAsync(
                new CommandDefinition("DELETE FROM work_items", cancellationToken: TestContext.CancellationToken)));
            Assert.IsInstanceOfType(ex, Database.ExpectedDbExceptionType);
        }

        // Regular writable factory must still write cleanly afterwards (verifies pooled connections reset session state).
        var added = WorkItem.Create("US-AFTER-RO", "Write still works", DateTimeOffset.UnixEpoch);
        Assert.IsTrue(await Repository.TryAddAsync(added, TestContext.CancellationToken));
        Assert.AreEqual(added, await Repository.GetByIdAsync(added.Id, TestContext.CancellationToken));
    }

    private Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest? page = null) =>
        Repository.SearchAsync(filter, page ?? new PageRequest(), TestContext.CancellationToken);

    private static IEnumerable<string?> FileNames(string migrationsDir) =>
        Directory.EnumerateFiles(migrationsDir, "*.sql").Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase);

    private async Task<WorkItemNoteRepository> CreateNoteRepositoryAsync()
    {
        await using var connection = await Database.Factory.OpenConnectionAsync(TestContext.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE work_item_notes (
                work_item_id VARCHAR(36)  NOT NULL,
                note         VARCHAR(200) NOT NULL
            )
            """,
            cancellationToken: TestContext.CancellationToken));
        return new WorkItemNoteRepository(Database.Factory);
    }


    /// <summary>Minimal second repository to verify multi-repository transactions end-to-end.</summary>
    private sealed class WorkItemNoteRepository(IDbConnectionFactory connections)
    {
        public async Task AddAsync(Guid workItemId, string note, CancellationToken cancellationToken)
        {
            await using var lease = await connections.AcquireConnectionAsync(cancellationToken);
            await lease.Connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO work_item_notes (work_item_id, note) VALUES (@WorkItemId, @Note)",
                new { WorkItemId = workItemId.ToString("D"), Note = note },
                transaction: lease.Transaction,
                cancellationToken: cancellationToken));
        }

        public async Task<IReadOnlyList<string>> ListForAsync(Guid workItemId, CancellationToken cancellationToken)
        {
            await using var lease = await connections.AcquireConnectionAsync(cancellationToken);
            var rows = await lease.Connection.QueryAsync<string>(new CommandDefinition(
                "SELECT note FROM work_item_notes WHERE work_item_id = @WorkItemId ORDER BY note",
                new { WorkItemId = workItemId.ToString("D") },
                transaction: lease.Transaction,
                cancellationToken: cancellationToken));
            return [.. rows];
        }
    }
}

[TestClass]
public sealed class SqliteDatabaseTests : DatabaseTests
{
    internal override TestDatabase CreateDatabase() => new SqliteTestDatabase();

    // Bug caught: a pooled connection that stays read-only and is then handed to code that wants to write.
    [TestMethod]
    public async Task ReadOnlyDatabase_LeavesPooledConnectionsWritable()
    {
        await MigrateAsync();
        var pooled = Database.ConnectionString.Replace("Pooling=False", "Pooling=True", StringComparison.Ordinal);
        await using var write = new SqliteConnection(pooled);
        try
        {
            await new ReadOnlyDatabase(Database.Provider, pooled, SqlDialect.Sqlite)
                .QueryAsync<string>("SELECT code FROM work_items", cancellationToken: TestContext.CancellationToken);

            Assert.AreEqual(0, await write.ExecuteAsync("DELETE FROM work_items"));
        }
        finally
        {
            SqliteConnection.ClearAllPools(); // Windows cannot delete the file while the pool holds it
        }
    }

    // Bug caught: "cannot rollback" in place of the reason why the migration failed.
    [TestMethod]
    public async Task MigrationRunner_ReportsTheFirstFailureAndNotTheOneOfTidyingUp()
    {
        var migrations = Directory.CreateDirectory(Path.Combine(TempDir, "migrations")).FullName;
        await File.WriteAllTextAsync(Path.Combine(migrations, "001_twice.sql"),
            "CREATE TABLE t (id INT UNIQUE ON CONFLICT ROLLBACK); INSERT INTO t VALUES (1); INSERT INTO t VALUES (1);",
            TestContext.CancellationToken);

        var error = await Assert.ThrowsExactlyAsync<SqliteException>(
            () => Runner.ApplyMigrationsAsync(migrations, TestContext.CancellationToken));

        Assert.Contains("UNIQUE constraint failed", error.Message);
    }
}

[TestClass]
[RequireEnvironmentVariable(TestDatabase.PostgresEnvVar)]
public sealed class PostgresDatabaseTests : DatabaseTests
{
    internal override TestDatabase CreateDatabase() => new PostgresTestDatabase();
}

[TestClass]
[RequireEnvironmentVariable(TestDatabase.SqlServerEnvVar)]
public sealed class SqlServerDatabaseTests : DatabaseTests
{
    internal override TestDatabase CreateDatabase() => new SqlServerTestDatabase();
}

[TestClass]
public sealed class DbTransactionScopeCleanupTests
{
    public TestContext TestContext { get; set; } = null!;

    // Bug caught: a throwing transaction/connection DisposeAsync on rollback masking the real work exception.
    [TestMethod]
    public async Task RunAsync_PreservesWorkExceptionWhenRollbackAndDisposeFail()
    {
        var factory = new FaultingConnectionFactory(throwOnRollback: true, throwOnDispose: true);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            DbTransactionScope.RunAsync(
                factory,
                static (_, _) => Task.FromException(new InvalidOperationException("business boom")),
                TestContext.CancellationToken));

        Assert.AreEqual("business boom", ex.Message);
    }

    // Bug caught: silently swallowing rollback failure when work returns normally without calling CommitAsync.
    [TestMethod]
    public async Task RunAsync_SurfacesRollbackFailureOnNormalEarlyReturn()
    {
        var factory = new FaultingConnectionFactory(throwOnRollback: true, throwOnDispose: false);

        var ex = await Assert.ThrowsExactlyAsync<FaultingDbException>(() =>
            DbTransactionScope.RunAsync(
                factory,
                static (_, _) => Task.FromResult("not committed"),
                TestContext.CancellationToken));

        Assert.AreEqual("rollback broke", ex.Message);
    }

    private sealed class FaultingDbException(string message) : DbException(message);

    private sealed class FaultingConnectionFactory(bool throwOnRollback, bool throwOnDispose) : IDbConnectionFactory
    {
        public SqlDialect Dialect => SqlDialect.Sqlite;

        public bool IsUniqueViolation(DbException exception) => false;

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DbConnection>(new FaultingConnection(throwOnRollback, throwOnDispose));
    }

    private sealed class FaultingConnection(bool throwOnRollback, bool throwOnDispose) : DbConnection
    {
        private System.Data.ConnectionState _state = System.Data.ConnectionState.Open;

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "1.0";

        public override System.Data.ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close() => _state = System.Data.ConnectionState.Closed;

        public override void Open() => _state = System.Data.ConnectionState.Open;

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) =>
            new FaultingTransaction(this, throwOnRollback, throwOnDispose);

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        public override ValueTask DisposeAsync() =>
            throwOnDispose ? ValueTask.FromException(new FaultingDbException("connection dispose broke")) : base.DisposeAsync();
    }

    private sealed class FaultingTransaction(DbConnection connection, bool throwOnRollback, bool throwOnDispose) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
            if (throwOnRollback)
            {
                throw new FaultingDbException("rollback broke");
            }
        }

        public override Task RollbackAsync(CancellationToken cancellationToken = default) =>
            throwOnRollback ? Task.FromException(new FaultingDbException("rollback broke")) : Task.CompletedTask;

        public override ValueTask DisposeAsync() =>
            throwOnDispose ? ValueTask.FromException(new FaultingDbException("transaction dispose broke")) : base.DisposeAsync();
    }
}
