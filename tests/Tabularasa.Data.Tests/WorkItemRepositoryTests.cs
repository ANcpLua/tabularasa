using System.Data.Common;
using Dapper;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Data.Tests;

/// <summary>Runs the same data-layer contract against SQLite always, and against PostgreSQL or SQL Server when configured.</summary>
public abstract class WorkItemRepositoryContractTests
{
    private string _tempDir = null!;
    private TestDatabase _database = null!;
    private SqlMigrationRunner _runner = null!;
    private WorkItemRepository _repository = null!;

    public TestContext TestContext { get; set; } = null!;

    internal abstract TestDatabase CreateDatabase();

    [TestInitialize]
    public async Task SetUpAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _database = CreateDatabase();
        await _database.InitializeAsync(TestContext.CancellationToken);
        _runner = new SqlMigrationRunner(_database.Factory, _database.Dialect);
        _repository = new WorkItemRepository(_database.Factory);
    }

    [TestCleanup]
    public async Task TearDownAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task MigrationRunnerIsIdempotentAndAppliesOnce()
    {
        var migrationsDir = FindRepoPath("sql", "migrations");

        var firstRun = await _runner.ApplyMigrationsAsync(migrationsDir, TestContext.CancellationToken);
        var secondRun = await _runner.ApplyMigrationsAsync(migrationsDir, TestContext.CancellationToken);

        Assert.AreSequenceEqual(["001_init.sql", "002_work_item_version.sql"], firstRun);
        Assert.IsEmpty(secondRun);
    }

    [TestMethod]
    public async Task MigrationRunnerDetectsTamperedMigration()
    {
        var localMigrations = Path.Combine(_tempDir, "migrations");
        Directory.CreateDirectory(localMigrations);
        var file = Path.Combine(localMigrations, "001_init.sql");
        File.Copy(Path.Combine(FindRepoPath("sql", "migrations"), "001_init.sql"), file);

        await _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);
        await File.AppendAllTextAsync(file, "\n-- tampered\n", TestContext.CancellationToken);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));
        Assert.Contains("001_init.sql", ex.Message);
    }

    [TestMethod]
    public async Task MigrationRunnerRollsBackFailedMigrationWithoutRecordingIt()
    {
        var localMigrations = Path.Combine(_tempDir, "migrations");
        Directory.CreateDirectory(localMigrations);
        File.Copy(
            Path.Combine(FindRepoPath("sql", "migrations"), "001_init.sql"),
            Path.Combine(localMigrations, "001_init.sql"));
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "002_broken.sql"),
            "CREATE TABLE partial_ok (id INT); THIS IS NOT VALID SQL;",
            TestContext.CancellationToken);

        var ex = await Assert.ThrowsAsync<DbException>(
            () => _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));
        Assert.IsInstanceOfType(ex, _database.ExpectedDbExceptionType);

        // Fix the broken migration and confirm it now runs cleanly because the failed attempt rolled back.
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "002_broken.sql"),
            "CREATE TABLE partial_ok (id INT NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);

        var retry = await _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);
        Assert.HasCount(1, retry);
        Assert.AreEqual("002_broken.sql", retry[0]);
    }

    // Bug caught: applying a backfilled migration inserted before an already-applied number, or half-applying later files first.
    [TestMethod]
    public async Task MigrationRunner_RejectsOutOfOrderMigrationInsertedInMiddle()
    {
        var localMigrations = Path.Combine(_tempDir, "migrations");
        Directory.CreateDirectory(localMigrations);
        File.Copy(
            Path.Combine(FindRepoPath("sql", "migrations"), "001_init.sql"),
            Path.Combine(localMigrations, "001_init.sql"));
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "003_notes.sql"),
            "CREATE TABLE notes (id VARCHAR(36) NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);

        await _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);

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
            () => _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));
        Assert.Contains("002_late.sql", ex.Message);
        Assert.Contains("003_notes.sql", ex.Message);

        await using var conn = await _database.Factory.OpenConnectionAsync(TestContext.CancellationToken);
        var recorded = (await conn.QueryAsync<string>(
            new CommandDefinition("SELECT name FROM schema_migrations ORDER BY name", cancellationToken: TestContext.CancellationToken)))
            .ToArray();
        Assert.AreSequenceEqual(["001_init.sql", "003_notes.sql"], recorded);
    }

    // Bug caught: two parallel startups racing on schema_migrations creation or both applying migrations / crashing with busy or duplicate table.
    [TestMethod]
    public async Task MigrationRunner_SerializesConcurrentStartsSoOnlyOneApplies()
    {
        var migrationsDir = FindRepoPath("sql", "migrations");
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var runner = new SqlMigrationRunner(_database.Factory, _database.Dialect);
            await startGate.Task;
            return await runner.ApplyMigrationsAsync(migrationsDir, TestContext.CancellationToken);
        }, TestContext.CancellationToken)).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        var winners = results.Where(static r => r.Count > 0).ToArray();
        var waiters = results.Where(static r => r.Count == 0).ToArray();
        Assert.HasCount(1, winners);
        Assert.HasCount(3, waiters);
        Assert.AreSequenceEqual(["001_init.sql", "002_work_item_version.sql"], winners[0]);
    }

    [TestMethod]
    public async Task SeedIsIdempotentAndPopulatesReadableItems()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var seedDir = FindRepoPath("sql", "seed");

        await _runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);
        await _runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);

        var openItems = (await SearchAsync(new WorkItemFilter(WorkItemStatus.Open))).Items;
        var doneItems = (await SearchAsync(new WorkItemFilter(WorkItemStatus.Done))).Items;

        Assert.HasCount(1, openItems);
        Assert.AreEqual("US-001", openItems[0].Code);
        Assert.HasCount(1, doneItems);
        Assert.AreEqual("US-002", doneItems[0].Code);
    }

    [TestMethod]
    public async Task Repository_WritesReadsChangesAndDeletes()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var item = WorkItem.Create("US-100", "Erster Durchstich", new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero));

        Assert.IsTrue(await _repository.TryAddAsync(item, TestContext.CancellationToken));
        Assert.AreEqual(item, await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.AreEqual(item, await _repository.GetByCodeAsync("US-100", TestContext.CancellationToken));
        Assert.IsNull(await _repository.GetByCodeAsync("DOES-NOT-EXIST", TestContext.CancellationToken));

        var moved = item.MoveTo(WorkItemStatus.InProgress);
        Assert.IsTrue(await _repository.TryUpdateAsync(moved, TestContext.CancellationToken));
        Assert.AreEqual(moved, await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.IsFalse(await _repository.TryUpdateAsync(moved, TestContext.CancellationToken), "the same version twice");

        Assert.IsTrue(await _repository.DeleteAsync(item.Id, TestContext.CancellationToken));
        Assert.IsFalse(await _repository.DeleteAsync(item.Id, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task TryAdd_SaysNoToACodeThatIsTaken()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        await _repository.TryAddAsync(WorkItem.Create("US-1", "a", DateTimeOffset.UnixEpoch), TestContext.CancellationToken);

        Assert.IsFalse(await _repository.TryAddAsync(
            WorkItem.Create("US-1", "b", DateTimeOffset.UnixEpoch), TestContext.CancellationToken));
    }

    // Bug caught: PostgreSQL LIKE being case-sensitive (returning 0 hits for "erfass"), or unescaped %, _, [, \ wildcards.
    [TestMethod]
    [DataRow("100%", "US-1", DisplayName = "% is a percent sign and no wildcard")]
    [DataRow("a_b", "US-2", DisplayName = "_ is an underscore and no wildcard")]
    [DataRow("[x]", "US-3", DisplayName = "brackets are brackets")]
    [DataRow(@"a\b", "US-6", DisplayName = "backslash is a literal backslash")]
    [DataRow("erfass", "US-5", DisplayName = "search ignores letter case")]
    public async Task Search_FindsTheTextAsItWasTyped(string text, string expectedCode)
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        foreach (var (code, title) in new[]
        {
            ("US-1", "100% fertig"),
            ("US-2", "a_b"),
            ("US-3", "[x]"),
            ("US-4", "100 aXb x ab"),
            ("US-5", "Erfassen"),
            ("US-6", @"Pfad a\b"),
        })
        {
            await _repository.TryAddAsync(WorkItem.Create(code, title, DateTimeOffset.UnixEpoch), TestContext.CancellationToken);
        }

        Assert.AreEqual(expectedCode, Assert.ContainsSingle((await SearchAsync(new WorkItemFilter(Text: text))).Items).Code);
    }

    // Bug caught: dropping a filter predicate or joining conditions wrong when Status and Text are combined.
    [TestMethod]
    public async Task Search_CombinesStatusAndTextFilters()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var openMatch = WorkItem.Create("US-1", "Rechnung pruefen", DateTimeOffset.UnixEpoch);
        var doneMatch = WorkItem.Create("US-2", "Rechnung buchen", DateTimeOffset.UnixEpoch.AddMinutes(1)).MoveTo(WorkItemStatus.Done);
        var openOther = WorkItem.Create("US-3", "Lagerbestand", DateTimeOffset.UnixEpoch.AddMinutes(2));
        await _repository.TryAddAsync(openMatch, TestContext.CancellationToken);
        await _repository.TryAddAsync(doneMatch, TestContext.CancellationToken);
        await _repository.TryAddAsync(openOther, TestContext.CancellationToken);

        var page = await SearchAsync(new WorkItemFilter(WorkItemStatus.Open, "rechnung"));

        Assert.AreEqual(1, page.TotalCount);
        Assert.AreEqual("US-1", Assert.ContainsSingle(page.Items).Code);
    }

    [TestMethod]
    public async Task Search_ReturnsOnePageAndTheWholeCount()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        for (var i = 1; i <= 5; i++)
        {
            await _repository.TryAddAsync(
                WorkItem.Create($"US-{i}", "t", DateTimeOffset.UnixEpoch.AddDays(i)), TestContext.CancellationToken);
        }

        var page = await SearchAsync(new WorkItemFilter(), new PageRequest(2, 2));

        Assert.AreSequenceEqual(["US-3", "US-4"], page.Items.Select(static item => item.Code));
        Assert.AreEqual(5, page.TotalCount);
    }

    // Bug caught: a repository opening its own connection instead of joining the active DbTransactionScope, leaving step 1 committed on abort.
    [TestMethod]
    public async Task TransactionScope_RollsBackBothRepositoriesWhenAbortedInTheMiddle()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var notes = await CreateNoteRepositoryAsync();
        var item = WorkItem.Create("US-TX-1", "Atomarer Schritt", DateTimeOffset.UnixEpoch);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            DbTransactionScope.RunAsync(_database.Factory, async (_, ct) =>
            {
                Assert.IsTrue(await _repository.TryAddAsync(item, ct));
                await notes.AddAsync(item.Id, "first note", ct);
                throw new InvalidOperationException("Simulated failure halfway through");
            }, TestContext.CancellationToken));

        Assert.IsNull(await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.IsEmpty(await notes.ListForAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: auto-committing when a service returns an expected Result<T>.Failure without throwing.
    [TestMethod]
    public async Task TransactionScope_RollsBackOnEarlyReturnWithoutCommit()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var notes = await CreateNoteRepositoryAsync();
        var item = WorkItem.Create("US-TX-2", "Early return", DateTimeOffset.UnixEpoch);

        var result = await DbTransactionScope.RunAsync<Result<WorkItem>>(_database.Factory, async (_, ct) =>
        {
            Assert.IsTrue(await _repository.TryAddAsync(item, ct));
            await notes.AddAsync(item.Id, "pending note", ct);
            return AppError.Conflict("step2.failed", "Second step declined.");
        }, TestContext.CancellationToken);

        Assert.IsInstanceOfType<Result<WorkItem>.Failure>(result);
        Assert.IsNull(await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.IsEmpty(await notes.ListForAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: failing to commit or share the transaction across both repositories on the happy path.
    [TestMethod]
    public async Task TransactionScope_CommitsBothRepositoriesTogether()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var notes = await CreateNoteRepositoryAsync();
        var item = WorkItem.Create("US-TX-3", "Committed pair", DateTimeOffset.UnixEpoch);

        await DbTransactionScope.RunAsync(_database.Factory, async (tx, ct) =>
        {
            Assert.IsTrue(await _repository.TryAddAsync(item, ct));
            await notes.AddAsync(item.Id, "saved together", ct);
            await tx.CommitAsync(ct);
        }, TestContext.CancellationToken);

        Assert.AreEqual(item, await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.AreSequenceEqual(["saved together"], await notes.ListForAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: nested DbTransactionScope silently opening a second independent connection on the same factory.
    [TestMethod]
    public async Task TransactionScope_RejectsNestedScopeOnSameFactory()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            DbTransactionScope.RunAsync(_database.Factory, async (_, ct) =>
                await DbTransactionScope.RunAsync(_database.Factory, static (_, _) => Task.CompletedTask, ct),
                TestContext.CancellationToken));
    }

    // Bug caught: ReadOnlyDatabase allowing write SQL, stacked queries, writable CTEs, or falsely blocking harmless literals/comments.
    [TestMethod]
    public async Task ReadOnlyDatabase_ReadsRowsAndRefusesWriteQueries()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        await _runner.ApplySeedScriptsAsync(FindRepoPath("sql", "seed"), TestContext.CancellationToken);
        var readOnly = new ReadOnlyDatabase(_database.Provider, _database.ConnectionString, _database.Dialect);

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

    // Bug caught: omitting session-level read-only enforcement (SQLite PRAGMA query_only / PostgreSQL READ ONLY) or poisoning the connection pool.
    [TestMethod]
    public async Task ReadOnlyDatabase_EnforcesSessionReadOnlyInDatabaseWithoutPoisoningPool()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        await _runner.ApplySeedScriptsAsync(FindRepoPath("sql", "seed"), TestContext.CancellationToken);
        var readOnly = new ReadOnlyDatabase(_database.Provider, _database.ConnectionString, _database.Dialect);

        if (_database.Dialect is SqlDialect.Sqlite or SqlDialect.PostgreSql)
        {
            await using var rawConn = await readOnly.OpenReadOnlyConnectionAsync(TestContext.CancellationToken);
            var ex = await Assert.ThrowsAsync<DbException>(() => rawConn.ExecuteAsync(
                new CommandDefinition("DELETE FROM work_items", cancellationToken: TestContext.CancellationToken)));
            Assert.IsInstanceOfType(ex, _database.ExpectedDbExceptionType);
        }

        // Regular writable factory must still write cleanly afterwards (verifies pooled connections reset session state).
        var added = WorkItem.Create("US-AFTER-RO", "Write still works", DateTimeOffset.UnixEpoch);
        Assert.IsTrue(await _repository.TryAddAsync(added, TestContext.CancellationToken));
        Assert.AreEqual(added, await _repository.GetByIdAsync(added.Id, TestContext.CancellationToken));
    }

    private Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest? page = null) =>
        _repository.SearchAsync(filter, page ?? new PageRequest(), TestContext.CancellationToken);

    private async Task<WorkItemNoteRepository> CreateNoteRepositoryAsync()
    {
        await using var connection = await _database.Factory.OpenConnectionAsync(TestContext.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE work_item_notes (
                work_item_id VARCHAR(36)  NOT NULL,
                note         VARCHAR(200) NOT NULL
            )
            """,
            cancellationToken: TestContext.CancellationToken));
        return new WorkItemNoteRepository(_database.Factory);
    }

    internal static string FindRepoPath(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tabularasa.slnx")))
            {
                return Path.Combine([dir.FullName, .. segments]);
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate tabularasa.slnx above test output directory.");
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
public sealed class SqliteWorkItemRepositoryTests : WorkItemRepositoryContractTests
{
    internal override TestDatabase CreateDatabase() => new SqliteTestDatabase();
}

[TestClass]
[RequireEnvironmentVariable(TestDatabase.PostgresEnvVar)]
public sealed class PostgresWorkItemRepositoryTests : WorkItemRepositoryContractTests
{
    internal override TestDatabase CreateDatabase() => new PostgresTestDatabase();
}

[TestClass]
[RequireEnvironmentVariable(TestDatabase.SqlServerEnvVar)]
public sealed class SqlServerWorkItemRepositoryTests : WorkItemRepositoryContractTests
{
    internal override TestDatabase CreateDatabase() => new SqlServerTestDatabase();
}
