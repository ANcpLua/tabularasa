using System.Globalization;

namespace Tabularasa.Testing.Tests;

[TestClass]
public sealed class CombinationsTests
{
    /// <summary>Catches skipped combinations, unhandled exceptions, locale-dependent decimal commas, or broken pipe cells.</summary>
    [TestMethod]
    public void Run_EvaluatesAllCombinationsCapturesExceptionsAndIgnoresCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            var table = Combinations.Run(
                [-1m, 0m, 12.50m],
                ["standard", "vip|gold"],
                static (amount, tier) =>
                {
                    if (amount < 0m)
                    {
                        throw new ArgumentOutOfRangeException(nameof(amount), "Amount must not be negative.");
                    }

                    var factor = tier.StartsWith("vip", StringComparison.Ordinal) ? 0.9m : 1m;
                    return Math.Round(amount * factor, 2, MidpointRounding.AwayFromZero);
                });

            Golden.Check(table);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>Catches silently producing an empty 0-row table when an input sequence is empty.</summary>
    [TestMethod]
    public void Run_EmptyInputThrowsArgumentException()
    {
        var ex = Assert.ThrowsExactly<ArgumentException>(() =>
            Combinations.Run(Array.Empty<int>(), static x => x * 2));

        Assert.AreEqual("values1", ex.ParamName);
    }

    /// <summary>Catches losing shared GUID relationships across rows when scrubbing a 4-input combination table.</summary>
    [TestMethod]
    public void Run_FourInputsPreservesSharedGuidsAcrossRowsWhenScrubbed()
    {
        var sharedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();

        var table = Combinations.Run(
            [1],
            ["a", "b"],
            [false, true],
            ["x"],
            (n, label, reuse, tag) => $"{n}:{label}:{tag}:{(reuse ? sharedId : otherId)}");

        var scrubbed = Scrub.Volatile(table);
        var lines = scrubbed.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.HasCount(6, lines);
        Assert.Contains("<guid_1>", lines[2]);
        Assert.Contains("<guid_2>", lines[3]);
        Assert.Contains("<guid_1>", lines[4]);
        Assert.Contains("<guid_2>", lines[5]);
    }
}
