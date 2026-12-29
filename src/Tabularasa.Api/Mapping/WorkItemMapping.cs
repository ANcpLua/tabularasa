using Tabularasa.Contracts;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Api.Mapping;

/// <summary>Written by hand on purpose: a forgotten field is a compiler error, and no mapping library is needed.</summary>
internal static class WorkItemMapping
{
    public static WorkItemDto ToDto(this WorkItem item) =>
        new(item.Id, item.Code, item.Title, item.Status.ToDto(), item.CreatedUtc, item.Version);

    public static WorkItemPageDto ToDto(this Page<WorkItem> page) =>
        new(page.Map(static item => item.ToDto()).Items, page.TotalCount, page.Request.Number, page.Request.Size);

    public static WorkItemStatusDto ToDto(this WorkItemStatus status) => status switch
    {
        WorkItemStatus.Open => WorkItemStatusDto.Open,
        WorkItemStatus.InProgress => WorkItemStatusDto.InProgress,
        WorkItemStatus.Done => WorkItemStatusDto.Done,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown status."),
    };

    public static WorkItemStatus ToDomain(this WorkItemStatusDto status) => status switch
    {
        WorkItemStatusDto.Open => WorkItemStatus.Open,
        WorkItemStatusDto.InProgress => WorkItemStatus.InProgress,
        WorkItemStatusDto.Done => WorkItemStatus.Done,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown status."),
    };
}
