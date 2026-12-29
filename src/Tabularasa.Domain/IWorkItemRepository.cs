namespace Tabularasa.Domain;

public interface IWorkItemRepository
{
    Task AddAsync(WorkItem item, CancellationToken cancellationToken = default);
    Task<WorkItem?> GetByCodeAsync(string code, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkItem>> ListByStatusAsync(WorkItemStatus status, CancellationToken cancellationToken = default);
    Task<bool> UpdateStatusAsync(Guid id, WorkItemStatus status, CancellationToken cancellationToken = default);
}
