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

    /// <summary>Transforms the value when this is a success; passes a failure through unchanged.</summary>
    public Result<TOut> Map<TOut>(Func<T, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return this switch
        {
            Success ok => map(ok.Value),
            Failure failed => failed.Error,
            _ => throw new InvalidOperationException($"Unknown result: {GetType()}"),
        };
    }

    /// <summary>Chains a step that can fail itself; stops at the first failure.</summary>
    public Result<TOut> Bind<TOut>(Func<T, Result<TOut>> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);

        return this switch
        {
            Success ok => bind(ok.Value),
            Failure failed => failed.Error,
            _ => throw new InvalidOperationException($"Unknown result: {GetType()}"),
        };
    }

    /// <summary>Asynchronously transforms the value when this is a success; passes a failure through unchanged.</summary>
    public async Task<Result<TOut>> MapAsync<TOut>(Func<T, Task<TOut>> map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return this switch
        {
            Success ok => await map(ok.Value).ConfigureAwait(false),
            Failure failed => failed.Error,
            _ => throw new InvalidOperationException($"Unknown result: {GetType()}"),
        };
    }

    /// <summary>Chains an asynchronous step that can fail itself; stops at the first failure.</summary>
    public Task<Result<TOut>> BindAsync<TOut>(Func<T, Task<Result<TOut>>> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);

        return this switch
        {
            Success ok => bind(ok.Value),
            Failure failed => Task.FromResult<Result<TOut>>(failed.Error),
            _ => throw new InvalidOperationException($"Unknown result: {GetType()}"),
        };
    }
}

/// <summary>Combines several checks so callers see every validation problem at once instead of one by one.</summary>
public static class Result
{
    /// <summary>Builds a validation error for a single field so it plugs straight into <see cref="Combine{T1,T2,TOut}" />.</summary>
    public static AppError FieldError(string field, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        return AppError.Validation(new Dictionary<string, string[]> { [field] = [message] });
    }

    /// <summary>Runs all field checks and builds the value only when none failed.</summary>
    public static Result<T> Validate<T>(Func<T> create, params (string Field, string? Error)[] checks)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(checks);

        Dictionary<string, List<string>>? problems = null;
        foreach (var (field, error) in checks)
        {
            if (error is null)
            {
                continue;
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(field);
            problems ??= [];
            AddMessage(problems, field, error);
        }

        if (problems is not null)
        {
            return ToValidationError(problems);
        }

        return create();
    }

    /// <summary>Combines two results, merging all validation field errors if either or both failed.</summary>
    public static Result<TOut> Combine<T1, T2, TOut>(
        Result<T1> first, Result<T2> second, Func<T1, T2, TOut> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(combine);

        if (first is Result<T1>.Success ok1 && second is Result<T2>.Success ok2)
        {
            return combine(ok1.Value, ok2.Value);
        }

        return MergeFailures([ErrorOf(first), ErrorOf(second)]);
    }

    /// <summary>Combines three results, merging all validation field errors if any failed.</summary>
    public static Result<TOut> Combine<T1, T2, T3, TOut>(
        Result<T1> first, Result<T2> second, Result<T3> third, Func<T1, T2, T3, TOut> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(third);
        ArgumentNullException.ThrowIfNull(combine);

        if (first is Result<T1>.Success ok1
            && second is Result<T2>.Success ok2
            && third is Result<T3>.Success ok3)
        {
            return combine(ok1.Value, ok2.Value, ok3.Value);
        }

        return MergeFailures([ErrorOf(first), ErrorOf(second), ErrorOf(third)]);
    }

    /// <summary>Combines four results, merging all validation field errors if any failed.</summary>
    public static Result<TOut> Combine<T1, T2, T3, T4, TOut>(
        Result<T1> first,
        Result<T2> second,
        Result<T3> third,
        Result<T4> fourth,
        Func<T1, T2, T3, T4, TOut> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(third);
        ArgumentNullException.ThrowIfNull(fourth);
        ArgumentNullException.ThrowIfNull(combine);

        if (first is Result<T1>.Success ok1
            && second is Result<T2>.Success ok2
            && third is Result<T3>.Success ok3
            && fourth is Result<T4>.Success ok4)
        {
            return combine(ok1.Value, ok2.Value, ok3.Value, ok4.Value);
        }

        return MergeFailures([ErrorOf(first), ErrorOf(second), ErrorOf(third), ErrorOf(fourth)]);
    }

    /// <summary>Collects a sequence of results into one list, or merges all validation errors when any item failed.</summary>
    public static Result<IReadOnlyList<T>> Collect<T>(IEnumerable<Result<T>> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        List<T>? values = [];
        List<AppError?>? errors = null;
        foreach (var result in results)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (result is Result<T>.Success ok)
            {
                values?.Add(ok.Value);
                continue;
            }

            values = null;
            errors ??= [];
            errors.Add(ErrorOf(result));
        }

        if (errors is not null)
        {
            return MergeFailures(errors);
        }

        return values!;
    }

    private static AppError? ErrorOf<T>(Result<T> result) => result switch
    {
        Result<T>.Success => null,
        Result<T>.Failure failed => failed.Error,
        _ => throw new InvalidOperationException($"Unknown result: {result.GetType()}"),
    };

    private static AppError MergeFailures(IReadOnlyList<AppError?> errors)
    {
        // Keep non-validation errors (NotFound, Conflict, Forbidden) instead of downgrading them to HTTP 400.
        foreach (var error in errors)
        {
            if (error is not null && error.Kind != ErrorKind.Validation)
            {
                return error;
            }
        }

        var merged = new Dictionary<string, List<string>>();
        foreach (var error in errors)
        {
            if (error is null)
            {
                continue;
            }

            if (error.Fields.Count == 0)
            {
                AddMessage(merged, error.Code, error.Message);
                continue;
            }

            foreach (var (field, messages) in error.Fields)
            {
                foreach (var message in messages)
                {
                    AddMessage(merged, field, message);
                }
            }
        }

        return ToValidationError(merged);
    }

    private static void AddMessage(Dictionary<string, List<string>> target, string field, string message)
    {
        if (!target.TryGetValue(field, out var list))
        {
            list = [];
            target[field] = list;
        }

        list.Add(message);
    }

    private static AppError ToValidationError(Dictionary<string, List<string>> problems)
    {
        var fields = new Dictionary<string, string[]>(problems.Count);
        foreach (var (field, messages) in problems)
        {
            fields[field] = [.. messages];
        }

        return AppError.Validation(fields);
    }
}
