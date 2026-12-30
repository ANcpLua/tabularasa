namespace Tabularasa.Testing.Tests;

[TestClass]
public sealed class DiffRunTests
{
    /// <summary>Catches reporting matching inputs, ignoring thrown exceptions, or passing when old and new disagree.</summary>
    [TestMethod]
    public void AssertSame_ReportsOnlyDifferingInputsAndCatchesExceptionMismatches()
    {
        int[] inputs = [-1, 0, 1, 2];

        var ex = Assert.ThrowsExactly<DiffMismatchException>(() => DiffRun.AssertSame(
            inputs,
            oldFunc: static x => x < 0 ? throw new ArgumentOutOfRangeException(nameof(x), "negative") : x * 10,
            newFunc: static x => x switch
            {
                < 0 => 0,
                2 => 25,
                _ => x * 10,
            }));

        Assert.Contains("Old and new differed on 2 of 4 inputs:", ex.Message);
        Assert.Contains("- -1", ex.Message);
        Assert.Contains("old: THROWS ArgumentOutOfRangeException:", ex.Message);
        Assert.Contains("new: 0", ex.Message);
        Assert.Contains("- 2", ex.Message);
        Assert.DoesNotContain("- 0\n", ex.Message);
        Assert.DoesNotContain("- 1\n", ex.Message);
    }

    /// <summary>Catches false diffs from independent random GUIDs and missed bugs when internal GUID relationships break.</summary>
    [TestMethod]
    public void AssertSame_ScrubsVolatileOutputsIndependentlyWhileCatchingBrokenRelationships()
    {
        // Both sides generate fresh GUIDs and timestamps, and reuse the same ID twice: must pass.
        DiffRun.AssertSame(
            ["A", "B"],
            oldFunc: static code =>
            {
                var id = Guid.NewGuid();
                return (code, id, id, DateTimeOffset.UtcNow);
            },
            newFunc: static code =>
            {
                var id = Guid.NewGuid();
                return (code, id, id, DateTimeOffset.UtcNow.AddSeconds(5));
            },
            scrub: true);

        // New side accidentally generates two different GUIDs instead of reusing one: must fail.
        var differences = DiffRun.Find(
            ["A"],
            oldFunc: static _ =>
            {
                var id = Guid.NewGuid();
                return (id, id);
            },
            newFunc: static _ => (Guid.NewGuid(), Guid.NewGuid()),
            scrub: true);

        var only = Assert.ContainsSingle(differences);
        Assert.AreEqual("(<guid_1>, <guid_1>)", only.Old);
        Assert.AreEqual("(<guid_1>, <guid_2>)", only.New);
    }

    /// <summary>Catches swallowing caller cancellation as a THROWS cell or missing async output differences.</summary>
    [TestMethod]
    public async Task AssertSameAsync_PropagatesCancellationAndCatchesAsyncDifferences()
    {
        await DiffRun.AssertSameAsync(
            [1, 2, 3],
            static (x, _) => Task.FromResult(x + 1),
            static (x, _) => Task.FromResult(x + 1),
            cancellationToken: TestContext.CancellationToken);

        var ex = await Assert.ThrowsExactlyAsync<DiffMismatchException>(() => DiffRun.AssertSameAsync(
            [1, 2],
            static (x, _) => Task.FromResult(x * 2),
            static (x, _) => Task.FromResult(x == 2 ? 5 : x * 2),
            cancellationToken: TestContext.CancellationToken));
        Assert.Contains("Old and new differed on 1 of 2 inputs:", ex.Message);

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => DiffRun.AssertSameAsync(
            [1],
            async (_, ct) =>
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return 1;
            },
            static (x, _) => Task.FromResult(x),
            cancellationToken: cts.Token));
    }

    /// <summary>Catches silently passing a parity check when zero inputs were supplied.</summary>
    [TestMethod]
    public void AssertSame_EmptyInputsThrowsArgumentException()
    {
        var ex = Assert.ThrowsExactly<ArgumentException>(() =>
            DiffRun.AssertSame(Array.Empty<int>(), static x => x, static x => x));

        Assert.AreEqual("inputs", ex.ParamName);
    }

    public TestContext TestContext { get; set; } = null!;
}
