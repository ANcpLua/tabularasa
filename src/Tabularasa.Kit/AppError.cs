namespace Tabularasa.Kit;

public enum ErrorKind
{
    Validation = 0,
    NotFound = 1,
    Conflict = 2,
    Forbidden = 3,
}

/// <summary>An expected failure, returned and not thrown. <see cref="Code" /> is stable, <see cref="Message" /> is for people.</summary>
public sealed record AppError(ErrorKind Kind, string Code, string Message)
{
    /// <summary>For <see cref="ErrorKind.Validation" />: the messages of each input field.</summary>
    public IReadOnlyDictionary<string, string[]> Fields { get; init; } = new Dictionary<string, string[]>();

    public static AppError Validation(IReadOnlyDictionary<string, string[]> fields) =>
        new(ErrorKind.Validation, "validation", "One or more fields are not valid.") { Fields = fields };

    public static AppError NotFound(string code, string message) => new(ErrorKind.NotFound, code, message);

    public static AppError Conflict(string code, string message) => new(ErrorKind.Conflict, code, message);

    public static AppError Forbidden(string code, string message) => new(ErrorKind.Forbidden, code, message);
}
