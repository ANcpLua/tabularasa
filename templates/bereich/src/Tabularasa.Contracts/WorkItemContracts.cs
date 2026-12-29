namespace Tabularasa.Contracts;

public enum WorkItemStatusDto
{
    Open = 0,
    InProgress = 1,
    Done = 2,
}

public sealed record WorkItemDto(
    Guid Id, string Code, string Title, WorkItemStatusDto Status, DateTimeOffset CreatedUtc, int Version);

public sealed record CreateWorkItemRequest(string? Code, string? Title);

public sealed record ChangeWorkItemStatusRequest(WorkItemStatusDto Status, int ExpectedVersion);

public sealed record WorkItemPageDto(IReadOnlyList<WorkItemDto> Items, long TotalCount, int Page, int PageSize);
