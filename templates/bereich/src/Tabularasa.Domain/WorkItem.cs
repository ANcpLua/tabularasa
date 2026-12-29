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

    private WorkItem(Guid id, string code, string title, WorkItemStatus status, DateTimeOffset createdUtc, int version)
    {
        Id = id;
        Code = code;
        Title = title;
        Status = status;
        CreatedUtc = createdUtc;
        Version = version;
    }

    public Guid Id { get; }

    public string Code { get; }

    public string Title { get; }

    public WorkItemStatus Status { get; }

    public DateTimeOffset CreatedUtc { get; }

    /// <summary>Starts at 1 and grows with each change, so that nobody writes over a change they have not seen.</summary>
    public int Version { get; }

    /// <summary>The messages of each field that is not valid; empty when the input can become a work item.</summary>
    public static IReadOnlyDictionary<string, string[]> Check(string? code, string? title)
    {
        var problems = new Dictionary<string, string[]>();
        AddProblem(problems, nameof(Code), code, MaxCodeLength);
        AddProblem(problems, nameof(Title), title, MaxTitleLength);
        return problems;
    }

    public static WorkItem Create(string code, string title, DateTimeOffset createdUtc) =>
        Rehydrate(Guid.CreateVersion7(createdUtc), code, title, WorkItemStatus.Open, createdUtc, version: 1);

    public static WorkItem Rehydrate(
        Guid id, string code, string title, WorkItemStatus status, DateTimeOffset createdUtc, int version)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Work item ID must not be empty.", nameof(id));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (Check(code, title) is { Count: > 0 } problems)
        {
            throw new ArgumentException(string.Join(' ', problems.SelectMany(static p => p.Value)));
        }

        return new WorkItem(id, code.Trim(), title.Trim(), status, createdUtc.ToUniversalTime(), version);
    }

    public bool CanMoveTo(WorkItemStatus newStatus) => (Status, newStatus) switch
    {
        (WorkItemStatus.Done, WorkItemStatus.Open) => false,
        _ => Enum.IsDefined(newStatus),
    };

    public WorkItem MoveTo(WorkItemStatus newStatus)
    {
        if (!CanMoveTo(newStatus))
        {
            throw new InvalidOperationException($"A work item cannot go from {Status} to {newStatus}.");
        }

        return new WorkItem(Id, Code, Title, newStatus, CreatedUtc, Version + 1);
    }

    private static void AddProblem(Dictionary<string, string[]> problems, string field, string? value, int maxLength)
    {
        string? problem = value?.Trim() switch
        {
            null or "" => $"{field} must not be empty.",
            { Length: var length } when length > maxLength => $"{field} must not be longer than {maxLength} characters.",
            _ => null,
        };

        if (problem is not null)
        {
            problems[field] = [problem];
        }
    }
}
