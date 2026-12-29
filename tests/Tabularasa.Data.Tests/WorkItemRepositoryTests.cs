using System.Data.Common;
using Microsoft.Data.Sqlite;
using Tabularasa.Data;
using Tabularasa.Domain;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Tabularasa.Data.Tests;

[TestClass]
public sealed class WorkItemRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteConnectionFactory _factory;
    private readonly SqlMigrationRunner _runner;
    private readonly WorkItemRepository _repository;

    public WorkItemRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.sqlite");
        _factory = new SqliteConnectionFactory($"Data Source={dbPath};Pooling=False");
        _runner = new SqlMigrationRunner(_factory, SqlDialect.Sqlite);
        _repository = new WorkItemRepository(_factory);
    }

    public TestContext TestContext { get; set; } = null!;

    public void Dispose()
    {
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

        Assert.HasCount(1, firstRun);
        Assert.AreEqual("001_init.sql", firstRun[0]);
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

        await Assert.ThrowsExactlyAsync<SqliteException>(
            () => _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken));

        // Fix the broken migration and confirm it now runs cleanly because the failed attempt rolled back.
        await File.WriteAllTextAsync(
            Path.Combine(localMigrations, "002_broken.sql"),
            "CREATE TABLE partial_ok (id INT NOT NULL PRIMARY KEY);",
            TestContext.CancellationToken);

        var retry = await _runner.ApplyMigrationsAsync(localMigrations, TestContext.CancellationToken);
        Assert.HasCount(1, retry);
        Assert.AreEqual("002_broken.sql", retry[0]);
    }

    [TestMethod]
    public async Task SeedIsIdempotentAndPopulatesReadableItems()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        var seedDir = FindRepoPath("sql", "seed");

        await _runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);
        await _runner.ApplySeedScriptsAsync(seedDir, TestContext.CancellationToken);

        var openItems = await _repository.ListByStatusAsync(WorkItemStatus.Open, TestContext.CancellationToken);
        var doneItems = await _repository.ListByStatusAsync(WorkItemStatus.Done, TestContext.CancellationToken);

        Assert.HasCount(1, openItems);
        Assert.AreEqual("US-001", openItems[0].Code);
        Assert.HasCount(1, doneItems);
        Assert.AreEqual("US-002", doneItems[0].Code);
    }

    [TestMethod]
    public async Task RepositoryRoundTripsUpdatesStatusAndEnforcesUniqueCode()
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);

        var createdAt = new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);
        var item = WorkItem.Create("US-100", "Erster sauberer Durchstich", createdAt);
        await _repository.AddAsync(item, TestContext.CancellationToken);

        var loaded = await _repository.GetByCodeAsync("US-100", TestContext.CancellationToken);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(item, loaded);
        Assert.IsNull(await _repository.GetByCodeAsync("DOES-NOT-EXIST", TestContext.CancellationToken));

        var updated = await _repository.UpdateStatusAsync(item.Id, WorkItemStatus.InProgress, TestContext.CancellationToken);
        Assert.IsTrue(updated);
        var reloaded = await _repository.GetByCodeAsync("US-100", TestContext.CancellationToken);
        Assert.IsNotNull(reloaded);
        Assert.AreEqual(WorkItemStatus.InProgress, reloaded.Status);

        var duplicate = WorkItem.Create("US-100", "Duplicate code must fail", createdAt);
        await Assert.ThrowsExactlyAsync<SqliteException>(
            () => _repository.AddAsync(duplicate, TestContext.CancellationToken));
    }

    [TestMethod]
    public void DomainRejectsInvalidInputAndDoneToOpenTransition()
    {
        var now = new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);

        Assert.ThrowsExactly<ArgumentException>(() => WorkItem.Create("   ", "Valid title", now));
        Assert.ThrowsExactly<ArgumentException>(() => WorkItem.Create("US-1", "", now));

        var done = WorkItem.Create("US-1", "Finish slice", now).TransitionTo(WorkItemStatus.Done);
        Assert.ThrowsExactly<InvalidOperationException>(() => done.TransitionTo(WorkItemStatus.Open));
    }

    private static string FindRepoPath(params string[] segments)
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

    private sealed class SqliteConnectionFactory(string connectionString) : IDbConnectionFactory
    {
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
    }
}
