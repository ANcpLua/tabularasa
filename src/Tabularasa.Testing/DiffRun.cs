using System.Globalization;
using System.Text;

namespace Tabularasa.Testing;

/// <summary>One input where the old and new implementations produced different outputs or exceptions.</summary>
public sealed record Difference<TInput>(TInput Input, string Old, string New);

/// <summary>Thrown by <see cref="DiffRun" /> when the old and new implementations disagree on one or more inputs.</summary>
public sealed class DiffMismatchException : Exception
{
    public DiffMismatchException()
    {
    }

    public DiffMismatchException(string message) : base(message)
    {
    }

    public DiffMismatchException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Runs an old and a new implementation over the same inputs and reports only the differences.</summary>
public static class DiffRun
{
    public static IReadOnlyList<Difference<TInput>> Find<TInput, TOld, TNew>(
        IEnumerable<TInput> inputs,
        Func<TInput, TOld> oldFunc,
        Func<TInput, TNew> newFunc,
        bool scrub = false)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(oldFunc);
        ArgumentNullException.ThrowIfNull(newFunc);

        var differences = new List<Difference<TInput>>();
        foreach (var input in inputs)
        {
            var oldText = Evaluate(() => oldFunc(input), scrub);
            var newText = Evaluate(() => newFunc(input), scrub);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                differences.Add(new Difference<TInput>(input, oldText, newText));
            }
        }

        return differences;
    }

    public static void AssertSame<TInput, TOld, TNew>(
        IEnumerable<TInput> inputs,
        Func<TInput, TOld> oldFunc,
        Func<TInput, TNew> newFunc,
        bool scrub = false)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var list = inputs as IReadOnlyList<TInput> ?? [.. inputs];
        if (list.Count == 0)
        {
            throw new ArgumentException("Inputs must not be empty.", nameof(inputs));
        }

        var differences = Find(list, oldFunc, newFunc, scrub);
        if (differences.Count == 0)
        {
            return;
        }

        throw new DiffMismatchException(FormatFailure(differences, list.Count));
    }

    public static async Task<IReadOnlyList<Difference<TInput>>> FindAsync<TInput, TOld, TNew>(
        IEnumerable<TInput> inputs,
        Func<TInput, CancellationToken, Task<TOld>> oldFunc,
        Func<TInput, CancellationToken, Task<TNew>> newFunc,
        bool scrub = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(oldFunc);
        ArgumentNullException.ThrowIfNull(newFunc);

        var differences = new List<Difference<TInput>>();
        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var oldText = await EvaluateAsync(() => oldFunc(input, cancellationToken), scrub, cancellationToken).ConfigureAwait(false);
            var newText = await EvaluateAsync(() => newFunc(input, cancellationToken), scrub, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                differences.Add(new Difference<TInput>(input, oldText, newText));
            }
        }

        return differences;
    }

    public static async Task AssertSameAsync<TInput, TOld, TNew>(
        IEnumerable<TInput> inputs,
        Func<TInput, CancellationToken, Task<TOld>> oldFunc,
        Func<TInput, CancellationToken, Task<TNew>> newFunc,
        bool scrub = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var list = inputs as IReadOnlyList<TInput> ?? [.. inputs];
        if (list.Count == 0)
        {
            throw new ArgumentException("Inputs must not be empty.", nameof(inputs));
        }

        var differences = await FindAsync(list, oldFunc, newFunc, scrub, cancellationToken).ConfigureAwait(false);
        if (differences.Count == 0)
        {
            return;
        }

        throw new DiffMismatchException(FormatFailure(differences, list.Count));
    }

    private static string Evaluate<TResult>(Func<TResult> call, bool scrub)
    {
        string text;
        try
        {
            text = ValueFormat.AsCell(call());
        }
        catch (Exception exception)
        {
            text = ValueFormat.FormatException(exception);
        }

        return scrub ? Scrub.Volatile(text) : text;
    }

    private static async Task<string> EvaluateAsync<TResult>(
        Func<Task<TResult>> call, bool scrub, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            var result = await call().ConfigureAwait(false);
            text = ValueFormat.AsCell(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            text = ValueFormat.FormatException(exception);
        }

        return scrub ? Scrub.Volatile(text) : text;
    }

    private static string FormatFailure<TInput>(IReadOnlyList<Difference<TInput>> differences, int totalCount)
    {
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"Old and new differed on {differences.Count} of {totalCount} inputs:\n");
        foreach (var difference in differences)
        {
            builder.Append(CultureInfo.InvariantCulture, $"- {ValueFormat.AsCell(difference.Input)}\n");
            builder.Append(CultureInfo.InvariantCulture, $"  old: {difference.Old}\n");
            builder.Append(CultureInfo.InvariantCulture, $"  new: {difference.New}\n");
        }

        return builder.ToString().TrimEnd('\n');
    }
}
