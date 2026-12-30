using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Data.Tests;

/// <summary>The SQL of the repository, run against a real database.</summary>
public abstract class WorkItemRepositoryTests : DatabaseTestBase
{
    private WorkItemRepository Repository => new(Database.Factory);

    // Bug caught: an UPDATE or DELETE whose WHERE is missing or too wide, so that it hits the row beside it as well.
    [TestMethod]
    public async Task Repository_WritesReadsChangesAndDeletes()
    {
        await MigrateAsync();
        var beside = WorkItem.Create("US-99", "Bleibt, wie es ist", DateTimeOffset.UnixEpoch);
        await Repository.TryAddAsync(beside, TestContext.CancellationToken);
        var item = WorkItem.Create("US-100", "Erster Durchstich", new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero));

        Assert.IsTrue(await Repository.TryAddAsync(item, TestContext.CancellationToken));
        Assert.AreEqual(item, await Repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.AreEqual(item, await Repository.GetByCodeAsync("US-100", TestContext.CancellationToken));
        Assert.IsNull(await Repository.GetByCodeAsync("DOES-NOT-EXIST", TestContext.CancellationToken));

        var moved = item.MoveTo(WorkItemStatus.InProgress);
        Assert.IsTrue(await Repository.TryUpdateAsync(moved, TestContext.CancellationToken));
        Assert.AreEqual(moved, await Repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
        Assert.IsFalse(await Repository.TryUpdateAsync(moved, TestContext.CancellationToken), "the same version twice");

        Assert.IsTrue(await Repository.DeleteAsync(item.Id, TestContext.CancellationToken));
        Assert.IsFalse(await Repository.DeleteAsync(item.Id, TestContext.CancellationToken));
        Assert.AreEqual(beside, Assert.ContainsSingle((await SearchAsync(new WorkItemFilter())).Items));
    }

    // Bug caught: one old row that breaks a rule of today takes the whole list down.
    [TestMethod]
    public async Task Search_ShowsARowThatWouldNotBeAcceptedToday()
    {
        await MigrateAsync();
        var old = WorkItem.Rehydrate(
            Guid.NewGuid(), " ", "", WorkItemStatus.Done, DateTimeOffset.UnixEpoch, version: 1);
        Assert.IsNotEmpty(WorkItem.Check(old.Code, old.Title));

        Assert.IsTrue(await Repository.TryAddAsync(old, TestContext.CancellationToken));

        Assert.AreEqual(old, Assert.ContainsSingle((await SearchAsync(new WorkItemFilter())).Items));
    }

    [TestMethod]
    public async Task TryAdd_SaysNoToACodeThatIsTaken()
    {
        await MigrateAsync();
        await Repository.TryAddAsync(WorkItem.Create("US-1", "a", DateTimeOffset.UnixEpoch), TestContext.CancellationToken);

        Assert.IsFalse(await Repository.TryAddAsync(
            WorkItem.Create("US-1", "b", DateTimeOffset.UnixEpoch), TestContext.CancellationToken));
    }

    // Bug caught: PostgreSQL LIKE being case-sensitive (returning 0 hits for "erfass"), or unescaped %, _, [, \ wildcards.
    [TestMethod]
    [DataRow("100%", "US-1", ArgumentsDisplayName = "% is a percent sign and no wildcard")]
    [DataRow("a_b", "US-2", ArgumentsDisplayName = "_ is an underscore and no wildcard")]
    [DataRow("[x]", "US-3", ArgumentsDisplayName = "brackets are brackets")]
    [DataRow(@"a\b", "US-6", ArgumentsDisplayName = "backslash is a literal backslash")]
    [DataRow("erfass", "US-5", ArgumentsDisplayName = "search ignores letter case")]
    public async Task Search_FindsTheTextAsItWasTyped(string text, string expectedCode)
    {
        await MigrateAsync();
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
            await Repository.TryAddAsync(WorkItem.Create(code, title, DateTimeOffset.UnixEpoch), TestContext.CancellationToken);
        }

        Assert.AreEqual(expectedCode, Assert.ContainsSingle((await SearchAsync(new WorkItemFilter(Text: text))).Items).Code);
    }

    // Bug caught: dropping a filter predicate or joining conditions wrong when Status and Text are combined.
    [TestMethod]
    public async Task Search_CombinesStatusAndTextFilters()
    {
        await MigrateAsync();
        var openMatch = WorkItem.Create("US-1", "Rechnung pruefen", DateTimeOffset.UnixEpoch);
        var doneMatch = WorkItem.Create("US-2", "Rechnung buchen", DateTimeOffset.UnixEpoch.AddMinutes(1)).MoveTo(WorkItemStatus.Done);
        var openOther = WorkItem.Create("US-3", "Lagerbestand", DateTimeOffset.UnixEpoch.AddMinutes(2));
        await Repository.TryAddAsync(openMatch, TestContext.CancellationToken);
        await Repository.TryAddAsync(doneMatch, TestContext.CancellationToken);
        await Repository.TryAddAsync(openOther, TestContext.CancellationToken);

        var page = await SearchAsync(new WorkItemFilter(WorkItemStatus.Open, "rechnung"));

        Assert.AreEqual(1, page.TotalCount);
        Assert.AreEqual("US-1", Assert.ContainsSingle(page.Items).Code);
    }

    [TestMethod]
    public async Task Search_ReturnsOnePageAndTheWholeCount()
    {
        await MigrateAsync();
        for (var i = 1; i <= 5; i++)
        {
            await Repository.TryAddAsync(
                WorkItem.Create($"US-{i}", "t", DateTimeOffset.UnixEpoch.AddDays(i)), TestContext.CancellationToken);
        }

        var page = await SearchAsync(new WorkItemFilter(), new PageRequest(2, 2));

        Assert.AreSequenceEqual(["US-3", "US-4"], page.Items.Select(static item => item.Code));
        Assert.AreEqual(5, page.TotalCount);
    }

    private Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest? page = null) =>
        Repository.SearchAsync(filter, page ?? new PageRequest(), TestContext.CancellationToken);
}

[TestClass]
public sealed class SqliteWorkItemRepositoryTests : WorkItemRepositoryTests
{
    internal override TestDatabase CreateDatabase() => new SqliteTestDatabase();
}

[TestClass]
[RequireEnvironmentVariable(TestDatabase.PostgresEnvVar)]
public sealed class PostgresWorkItemRepositoryTests : WorkItemRepositoryTests
{
    internal override TestDatabase CreateDatabase() => new PostgresTestDatabase();
}

[TestClass]
[RequireEnvironmentVariable(TestDatabase.SqlServerEnvVar)]
public sealed class SqlServerWorkItemRepositoryTests : WorkItemRepositoryTests
{
    internal override TestDatabase CreateDatabase() => new SqlServerTestDatabase();
}
