using Microsoft.Data.Sqlite;
using Tabularasa.Data;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Data.Tests;

[TestClass]
public sealed class WorkItemRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DbConnectionFactory _factory;
    private readonly SqlMigrationRunner _runner;
    private readonly WorkItemRepository _repository;

    public WorkItemRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.sqlite");
        _factory = new DbConnectionFactory(
            SqliteFactory.Instance, $"Data Source={dbPath};Pooling=False", SqlDialect.Sqlite,
            static e => e is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 });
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

    [TestMethod]
    [DataRow("100%", "US-1", DisplayName = "% is a percent sign and no wildcard")]
    [DataRow("a_b", "US-2", DisplayName = "_ is an underscore and no wildcard")]
    [DataRow("[x]", "US-3", DisplayName = "brackets are brackets")]
    public async Task Search_FindsTheTextAsItWasTyped(string text, string expectedCode)
    {
        await _runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);
        foreach (var (code, title) in new[] { ("US-1", "100% fertig"), ("US-2", "a_b"), ("US-3", "[x]"), ("US-4", "100 aXb x") })
        {
            await _repository.TryAddAsync(WorkItem.Create(code, title, DateTimeOffset.UnixEpoch), TestContext.CancellationToken);
        }

        Assert.AreEqual(expectedCode, Assert.ContainsSingle((await SearchAsync(new WorkItemFilter(Text: text))).Items).Code);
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

    private Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest? page = null) =>
        _repository.SearchAsync(filter, page ?? new PageRequest(), TestContext.CancellationToken);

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
}
