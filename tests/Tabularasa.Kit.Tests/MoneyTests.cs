using System.Globalization;

namespace Tabularasa.Kit.Tests;

[TestClass]
public sealed class MoneyTests
{
    // Fails if Round ignores the explicit MidpointRounding mode and falls back to ToEven.
    [TestMethod]
    public void Round_UsesTheExplicitMidpointRule()
    {
        Assert.AreEqual(2.35m, Money.Round(2.345m, MidpointRounding.AwayFromZero));
        Assert.AreEqual(2.34m, Money.Round(2.345m, MidpointRounding.ToEven));
        Assert.AreEqual(-2.35m, Money.Round(-2.345m, MidpointRounding.AwayFromZero));
        Assert.AreEqual(-2.34m, Money.Round(-2.345m, MidpointRounding.ToEven));
        Assert.AreEqual(12.346m, Money.Round(12.3455m, MidpointRounding.AwayFromZero, decimals: 3));
    }

    // Fails if even allocation drops a cent or breaks sign symmetry on negative totals.
    [TestMethod]
    public void Allocate_EvenlyKeepsExactTotalForPositiveNegativeAndZero()
    {
        Assert.AreSequenceEqual([33.34m, 33.33m, 33.33m], Money.Allocate(100.00m, 3));
        Assert.AreSequenceEqual([-33.34m, -33.33m, -33.33m], Money.Allocate(-100.00m, 3));
        Assert.AreSequenceEqual([0.00m, 0.00m, 0.00m], Money.Allocate(0.00m, 3));
        Assert.AreSequenceEqual([4m, 3m, 3m], Money.Allocate(10m, 3, decimals: 0));
    }

    // Fails if remainder cents go blindly to index 0 or leak onto zero-weight line items.
    [TestMethod]
    public void Allocate_WeightedGivesRemainderToLargestFractionAndNeverToZeroWeight()
    {
        Assert.AreSequenceEqual([0.50m, 0.17m, 0.33m], Money.Allocate(1.00m, [3m, 1m, 2m]));
        Assert.AreSequenceEqual([0.00m, 0.01m, 0.00m], Money.Allocate(0.01m, [0m, 1m, 1m]));
        Assert.AreSequenceEqual([-1.67m, -3.33m, -5.00m], Money.Allocate(-10.00m, [10m, 20m, 30m]));
        Assert.AreSequenceEqual([33.34m, 33.33m, 33.33m], Money.Allocate(100.00m, [1m, 1m, 1m]));

        // Array.Sort keeps the order of equal items only up to 16 of them: a long invoice has more lines.
        Assert.AreSequenceEqual(
            Enumerable.Repeat(0.01m, 5).Concat(Enumerable.Repeat(0.00m, 35)),
            Money.Allocate(0.05m, Enumerable.Repeat(1m, 40).ToArray()));
    }

    // Fails if unrounded totals silently drop sub-cent fractions instead of throwing.
    [TestMethod]
    public void Allocate_RejectsUnroundedTotalsAndInvalidWeights()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Money.Allocate(10.005m, 2));
        Assert.ThrowsExactly<ArgumentException>(() => Money.Allocate(10.005m, [1m, 1m]));
        Assert.ThrowsExactly<ArgumentException>(() => Money.Allocate(10.00m, []));
        Assert.ThrowsExactly<ArgumentException>(() => Money.Allocate(10.00m, [0m, 0m]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Money.Allocate(10.00m, [1m, -1m]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Money.Allocate(10.00m, 0));

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var ex = Assert.ThrowsExactly<ArgumentException>(() => Money.Allocate(10.005m, 2));
            Assert.Contains("10.005", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
