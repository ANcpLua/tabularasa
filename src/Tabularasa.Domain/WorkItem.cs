namespace Tabularasa.Domain;

public enum WorkItemStatus
{
    Open = 0,
    InProgress = 1,
    Done = 2,
}

public sealed record WorkItem
{
    public const int MaxCodeLength = 32;
    public const int MaxTitleLength = 200;

    public Guid Id { get; }
    public string Code { get; }
    public string Title { get; }
    public WorkItemStatus Status { get; }
    public DateTimeOffset CreatedUtc { get; }

    private WorkItem(Guid id, string code, string title, WorkItemStatus status, DateTimeOffset createdUtc)
    {
        Id = id;
        Code = code;
        Title = title;
        Status = status;
        CreatedUtc = createdUtc;
    }

    public static WorkItem Create(string code, string title, DateTimeOffset createdUtc)
    {
        var normalizedCode = NormalizeRequired(code, MaxCodeLength, nameof(code));
        var normalizedTitle = NormalizeRequired(title, MaxTitleLength, nameof(title));
        return new WorkItem(Guid.CreateVersion7(), normalizedCode, normalizedTitle, WorkItemStatus.Open, createdUtc.ToUniversalTime());
    }

    public static WorkItem Rehydrate(Guid id, string code, string title, WorkItemStatus status, DateTimeOffset createdUtc)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Work item ID must not be empty.", nameof(id));
        }

        var normalizedCode = NormalizeRequired(code, MaxCodeLength, nameof(code));
        var normalizedTitle = NormalizeRequired(title, MaxTitleLength, nameof(title));
        return new WorkItem(id, normalizedCode, normalizedTitle, status, createdUtc.ToUniversalTime());
    }

    public WorkItem TransitionTo(WorkItemStatus next)
    {
        if (Status == WorkItemStatus.Done && next == WorkItemStatus.Open)
        {
            throw new InvalidOperationException("Completed work items cannot return directly to Open.");
        }

        return new WorkItem(Id, Code, Title, next, CreatedUtc);
    }

    private static string NormalizeRequired(string value, int maxLength, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"Value must not exceed {maxLength} characters.", paramName);
        }

        return trimmed;
    }
}
