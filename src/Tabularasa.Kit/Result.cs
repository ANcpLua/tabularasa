namespace Tabularasa.Kit;

/// <summary>Either a value or an <see cref="AppError" />. <see cref="Match{TOut}" /> makes the caller answer both.</summary>
public abstract record Result<T>
{
    private Result()
    {
    }

    public sealed record Success(T Value) : Result<T>;

    public sealed record Failure(AppError Error) : Result<T>;

    public static implicit operator Result<T>(T value) => new Success(value);

    public static implicit operator Result<T>(AppError error) => new Failure(error);

    public TOut Match<TOut>(Func<T, TOut> success, Func<AppError, TOut> failure)
    {
        ArgumentNullException.ThrowIfNull(success);
        ArgumentNullException.ThrowIfNull(failure);

        return this switch
        {
            Success ok => success(ok.Value),
            Failure failed => failure(failed.Error),
            _ => throw new InvalidOperationException($"Unknown result: {GetType()}"),
        };
    }
}
