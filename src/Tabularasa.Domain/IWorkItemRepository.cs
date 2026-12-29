using Tabularasa.Kit;

namespace Tabularasa.Domain;

/// <summary>What to look for. A value that is null does not narrow the search.</summary>
public sealed record WorkItemFilter(WorkItemStatus? Status = null, string? Text = null);

public interface IWorkItemRepository
{
    /// <summary>False when the code is taken.</summary>
    Task<bool> TryAddAsync(WorkItem item, CancellationToken cancellationToken = default);

    Task<WorkItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<WorkItem?> GetByCodeAsync(string code, CancellationToken cancellationToken = default);

    Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default);

    /// <summary>Writes the item over the version before it. False when someone else changed or deleted it in the meantime.</summary>
    Task<bool> TryUpdateAsync(WorkItem item, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
