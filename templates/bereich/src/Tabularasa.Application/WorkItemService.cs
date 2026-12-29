using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Application;

public interface IWorkItemService
{
    Task<Result<WorkItem>> CreateAsync(string? code, string? title, CancellationToken cancellationToken = default);

    Task<Result<WorkItem>> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default);

    Task<Result<WorkItem>> ChangeStatusAsync(
        Guid id, WorkItemStatus newStatus, int expectedVersion, CancellationToken cancellationToken = default);

    Task<Result<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>The rules of a use case. It knows neither HTTP nor SQL, so its tests need neither.</summary>
public sealed class WorkItemService(IWorkItemRepository repository, TimeProvider clock) : IWorkItemService
{
    public async Task<Result<WorkItem>> CreateAsync(
        string? code, string? title, CancellationToken cancellationToken = default)
    {
        if (WorkItem.Check(code, title) is { Count: > 0 } problems)
        {
            return AppError.Validation(problems);
        }

        var item = WorkItem.Create(code!, title!, clock.GetUtcNow());
        if (!await repository.TryAddAsync(item, cancellationToken).ConfigureAwait(false))
        {
            return AppError.Conflict("work_item.code_taken", $"The code '{item.Code}' is taken.");
        }

        return item;
    }

    public async Task<Result<WorkItem>> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (await repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false) is not { } item)
        {
            return Missing(id);
        }

        return item;
    }

    public Task<Page<WorkItem>> SearchAsync(
        WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default) =>
        repository.SearchAsync(filter, page, cancellationToken);

    public async Task<Result<WorkItem>> ChangeStatusAsync(
        Guid id, WorkItemStatus newStatus, int expectedVersion, CancellationToken cancellationToken = default)
    {
        if (await repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false) is not { } item)
        {
            return Missing(id);
        }

        if (item.Version != expectedVersion)
        {
            return Stale(item);
        }

        if (!item.CanMoveTo(newStatus))
        {
            return AppError.Conflict("work_item.status_not_allowed", $"A work item cannot go from {item.Status} to {newStatus}.");
        }

        var moved = item.MoveTo(newStatus);
        if (!await repository.TryUpdateAsync(moved, cancellationToken).ConfigureAwait(false))
        {
            return Stale(item);
        }

        return moved;
    }

    public async Task<Result<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!await repository.DeleteAsync(id, cancellationToken).ConfigureAwait(false))
        {
            return Missing(id);
        }

        return id;
    }

    private static AppError Missing(Guid id) => AppError.NotFound("work_item.not_found", $"There is no work item {id}.");

    private static AppError Stale(WorkItem item) => AppError.Conflict(
        "work_item.changed_meanwhile", $"Work item '{item.Code}' was changed by someone else. Load it again.");
}
