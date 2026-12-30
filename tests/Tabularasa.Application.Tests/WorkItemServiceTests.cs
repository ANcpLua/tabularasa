using Microsoft.Extensions.Time.Testing;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Application.Tests;

[TestClass]
public sealed class WorkItemServiceTests
{
    private static readonly DateTimeOffset s_now = new(2027, 1, 4, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeWorkItems _repository = new();
    private readonly WorkItemService _service;

    public WorkItemServiceTests() => _service = new WorkItemService(_repository, new FakeTimeProvider(s_now));

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Create_StoresATrimmedOpenItem()
    {
        var item = Value(await _service.CreateAsync(" US-1 ", " Erfassen ", TestContext.CancellationToken));

        Assert.AreEqual(("US-1", "Erfassen", WorkItemStatus.Open, s_now, 1),
            (item.Code, item.Title, item.Status, item.CreatedUtc, item.Version));
        Assert.AreEqual(item, await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken));
    }

    // Bug caught: local time in the database, where the list is sorted by the text of it. AreEqual on two
    // DateTimeOffset compares the moment only, so the offset needs an assertion of its own.
    [TestMethod]
    public void Create_KeepsTheTimeInUtc()
    {
        var item = WorkItem.Create("US-1", "Erfassen", s_now.ToOffset(TimeSpan.FromHours(1)));

        Assert.AreEqual(s_now, item.CreatedUtc);
        Assert.AreEqual(TimeSpan.Zero, item.CreatedUtc.Offset);
    }

    // Bug caught: a copied rule that checks one field and blames another, or blames one that is fine.
    [TestMethod]
    [DataRow(null, "x", "Code")]
    [DataRow("US-1", " ", "Title")]
    [DataRow(null, null, "Code", "Title")]
    public async Task Create_NamesExactlyTheFieldsThatAreNotValid(string? code, string? title, params string[] expected)
    {
        var error = Failure(await _service.CreateAsync(code, title, TestContext.CancellationToken));

        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.AreSequenceEqual(expected, error.Fields.Keys, SequenceOrder.InAnyOrder);
    }

    // Bug caught: a limit that is off by one, so that the database cuts the text or refuses it.
    [TestMethod]
    public void Check_AllowsTheLongestTextAndNotOneMore()
    {
        Assert.IsEmpty(WorkItem.Check(new string('x', WorkItem.MaxCodeLength), new string('x', WorkItem.MaxTitleLength)));
        Assert.AreSequenceEqual(
            ["Code", "Title"],
            WorkItem.Check(new string('x', WorkItem.MaxCodeLength + 1), new string('x', WorkItem.MaxTitleLength + 1)).Keys,
            SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task Create_RefusesACodeThatIsTaken()
    {
        await _service.CreateAsync("US-1", "a", TestContext.CancellationToken);

        Assert.AreEqual("work_item.code_taken",
            Failure(await _service.CreateAsync("US-1", "b", TestContext.CancellationToken)).Code);
    }

    [TestMethod]
    public async Task ChangeStatus_DoesNotWriteOverAChangeNobodySaw()
    {
        var item = Value(await _service.CreateAsync("US-1", "a", TestContext.CancellationToken));
        await _service.ChangeStatusAsync(item.Id, WorkItemStatus.InProgress, item.Version, TestContext.CancellationToken);

        var error = Failure(await _service.ChangeStatusAsync(item.Id, WorkItemStatus.Done, item.Version, TestContext.CancellationToken));

        Assert.AreEqual("work_item.changed_meanwhile", error.Code);
        Assert.AreEqual(WorkItemStatus.InProgress, (await _repository.GetByIdAsync(item.Id, TestContext.CancellationToken))!.Status);
    }

    [TestMethod]
    public async Task ChangeStatus_DoesNotReopenWhatIsDone()
    {
        var item = Value(await _service.CreateAsync("US-1", "a", TestContext.CancellationToken));
        var done = Value(await _service.ChangeStatusAsync(item.Id, WorkItemStatus.Done, item.Version, TestContext.CancellationToken));

        Assert.AreEqual("work_item.status_not_allowed",
            Failure(await _service.ChangeStatusAsync(item.Id, WorkItemStatus.Open, done.Version, TestContext.CancellationToken)).Code);
    }

    [TestMethod]
    public async Task WhatIsNotThere_IsNotFound()
    {
        var id = Guid.NewGuid();

        Assert.AreEqual(ErrorKind.NotFound, Failure(await _service.GetAsync(id, TestContext.CancellationToken)).Kind);
        Assert.AreEqual(ErrorKind.NotFound, Failure(await _service.DeleteAsync(id, TestContext.CancellationToken)).Kind);
        Assert.AreEqual(ErrorKind.NotFound,
            Failure(await _service.ChangeStatusAsync(id, WorkItemStatus.Done, 1, TestContext.CancellationToken)).Kind);
    }

    private static T Value<T>(Result<T> result) => Assert.IsInstanceOfType<Result<T>.Success>(result).Value;

    private static AppError Failure<T>(Result<T> result) => Assert.IsInstanceOfType<Result<T>.Failure>(result).Error;

    private sealed class FakeWorkItems : IWorkItemRepository
    {
        private readonly Dictionary<Guid, WorkItem> _items = [];

        public Task<bool> TryAddAsync(WorkItem item, CancellationToken cancellationToken = default) =>
            Task.FromResult(!_items.Values.Any(other => other.Code == item.Code) && _items.TryAdd(item.Id, item));

        public Task<WorkItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.GetValueOrDefault(id));

        public Task<WorkItem?> GetByCodeAsync(string code, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.Values.SingleOrDefault(item => item.Code == code));

        public Task<Page<WorkItem>> SearchAsync(
            WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<WorkItem>([.. _items.Values], _items.Count, page));

        public Task<bool> TryUpdateAsync(WorkItem item, CancellationToken cancellationToken = default)
        {
            if (!_items.TryGetValue(item.Id, out var stored) || stored.Version != item.Version - 1)
            {
                return Task.FromResult(false);
            }

            _items[item.Id] = item;
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.Remove(id));
    }
}
