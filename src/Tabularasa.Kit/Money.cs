using System.Globalization;

namespace Tabularasa.Kit;

/// <summary>Explicit rounding and cent-exact allocation for monetary amounts.</summary>
public static class Money
{
    /// <summary>Rounds an amount with an explicitly chosen <see cref="MidpointRounding" /> rule.</summary>
    public static decimal Round(decimal amount, MidpointRounding rounding, int decimals = 2)
    {
        ValidateDecimals(decimals);
        if (!Enum.IsDefined(rounding))
        {
            throw new ArgumentOutOfRangeException(nameof(rounding), rounding, "Unknown midpoint rounding mode.");
        }

        return Math.Round(amount, decimals, rounding);
    }

    /// <summary>
    /// Splits <paramref name="total" /> evenly across <paramref name="parts" /> so the shares sum back to
    /// <paramref name="total" /> without losing a minor unit.
    /// </summary>
    public static decimal[] Allocate(decimal total, int parts, int decimals = 2)
    {
        ValidateDecimals(decimals);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parts);
        EnsureAligned(total, decimals);

        var sign = total < 0m ? -1m : 1m;
        var unit = MinorUnit(decimals);
        var totalUnits = Math.Abs(total) / unit;
        var baseUnits = decimal.Truncate(totalUnits / parts);
        var remainder = (int)(totalUnits - (baseUnits * parts));

        var result = new decimal[parts];
        for (var i = 0; i < parts; i++)
        {
            var shareUnits = i < remainder ? baseUnits + 1m : baseUnits;
            result[i] = sign * shareUnits * unit;
        }

        return result;
    }

    /// <summary>
    /// Distributes <paramref name="total" /> proportionally to <paramref name="weights" /> using the largest-remainder
    /// method, so the shares always sum back to <paramref name="total" /> and zero-weight items stay at zero.
    /// </summary>
    public static decimal[] Allocate(decimal total, ReadOnlySpan<decimal> weights, int decimals = 2)
    {
        ValidateDecimals(decimals);
        EnsureAligned(total, decimals);

        if (weights.IsEmpty)
        {
            throw new ArgumentException("At least one weight is required.", nameof(weights));
        }

        var weightSum = 0m;
        foreach (var weight in weights)
        {
            if (weight < 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(weights), weight, "Weights must not be negative.");
            }

            weightSum += weight;
        }

        if (weightSum == 0m)
        {
            throw new ArgumentException("Sum of weights must be positive.", nameof(weights));
        }

        var sign = total < 0m ? -1m : 1m;
        var unit = MinorUnit(decimals);
        var totalUnits = Math.Abs(total) / unit;

        var floorUnits = new decimal[weights.Length];
        var remainders = new (decimal Numerator, int Index)[weights.Length];
        var allocated = 0m;
        var candidateCount = 0;

        for (var i = 0; i < weights.Length; i++)
        {
            var weight = weights[i];
            if (weight == 0m)
            {
                continue;
            }

            var product = totalUnits * weight;
            var floor = decimal.Truncate(product / weightSum);
            // Guard against decimal division rounding up at the 28th digit when the true quotient is just below an integer.
            if (floor * weightSum > product)
            {
                floor -= 1m;
            }

            floorUnits[i] = floor;
            allocated += floor;
            remainders[candidateCount++] = (product - (floor * weightSum), i);
        }

        var missingUnits = (int)(totalUnits - allocated);
        Array.Sort(remainders, 0, candidateCount, Comparer<(decimal Numerator, int Index)>.Create(static (a, b) =>
        {
            var byRemainder = b.Numerator.CompareTo(a.Numerator);
            return byRemainder != 0 ? byRemainder : a.Index.CompareTo(b.Index);
        }));

        for (var i = 0; i < missingUnits; i++)
        {
            floorUnits[remainders[i].Index] += 1m;
        }

        var result = new decimal[weights.Length];
        for (var i = 0; i < weights.Length; i++)
        {
            result[i] = sign * floorUnits[i] * unit;
        }

        return result;
    }

    private static void ValidateDecimals(int decimals)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 28);
    }

    private static void EnsureAligned(decimal total, int decimals)
    {
        if (Math.Round(total, decimals, MidpointRounding.ToZero) != total)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Total {total} has more than {decimals} decimal places. Round it first with Money.Round."),
                nameof(total));
        }
    }

    private static decimal MinorUnit(int decimals) => new(1, 0, 0, isNegative: false, scale: (byte)decimals);
}
