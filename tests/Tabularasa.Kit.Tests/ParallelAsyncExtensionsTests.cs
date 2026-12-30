using System.Runtime.CompilerServices;

namespace Tabularasa.Kit.Tests;

[TestClass]
public sealed class ParallelAsyncExtensionsTests
{
    public TestContext TestContext { get; set; } = null!;

    // Fails if Chunked drops the final partial block, reuses a mutated buffer, or validates size lazily.
    [TestMethod]
    public async Task Chunked_SplitsIntoFixedBlocksAndKeepsFinalPartialBlock()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => RangeAsync(3).Chunked(0, TestContext.CancellationToken));

        var chunks = new List<IReadOnlyList<int>>();
        await foreach (var chunk in RangeAsync(7).Chunked(3, TestContext.CancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.HasCount(3, chunks);
        Assert.AreSequenceEqual([0, 1, 2], chunks[0]);
        Assert.AreSequenceEqual([3, 4, 5], chunks[1]);
        Assert.AreSequenceEqual([6], chunks[2]);
    }

    // Fails if SelectParallelOrdered yields in completion order instead of original source order.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task SelectParallelOrdered_PreservesSourceOrderWhenHeadFinishesLast()
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = 0;

        var results = new List<int>();
        await foreach (var value in RangeAsync(4).SelectParallelOrdered(
            degreeOfParallelism: 4,
            async (item, ct) =>
            {
                if (item == 0)
                {
                    await releaseFirst.Task.WaitAsync(ct);
                    return 0;
                }

                if (Interlocked.Increment(ref fastDone) == 3)
                {
                    releaseFirst.TrySetResult();
                }

                return item * 10;
            },
            TestContext.CancellationToken))
        {
            results.Add(value);
        }

        Assert.AreSequenceEqual([0, 10, 20, 30], results);
    }

    // Fails if SelectParallelOrdered reads unboundedly ahead when the head item stalls.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task SelectParallelOrdered_BoundsMemoryWhenHeadItemStalls()
    {
        const int parallelism = 2;
        const int maxInFlight = parallelism * 2;
        var produced = 0;
        var fastCompleted = 0;
        var threeFastFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> TrackedSource([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 50; i++)
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref produced);
                yield return i;
                await Task.Yield();
            }
        }

        var consumer = Task.Run(async () =>
        {
            var items = new List<int>();
            await foreach (var value in TrackedSource(TestContext.CancellationToken).SelectParallelOrdered(
                parallelism,
                async (item, ct) =>
                {
                    if (item == 0)
                    {
                        await releaseHead.Task.WaitAsync(ct);
                        return item;
                    }

                    if (Interlocked.Increment(ref fastCompleted) == maxInFlight - 1)
                    {
                        threeFastFinished.TrySetResult();
                    }

                    return item;
                },
                TestContext.CancellationToken))
            {
                items.Add(value);
            }

            return items;
        }, TestContext.CancellationToken);

        await threeFastFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        // With all remaining permits consumed by waiting results, the source must pause at most at maxInFlight items.
        Assert.AreEqual(maxInFlight, Volatile.Read(ref produced));

        releaseHead.TrySetResult();
        var output = await consumer;
        Assert.AreSequenceEqual(Enumerable.Range(0, 50), output);
    }

    // Fails if a worker exception is swallowed or sibling workers are not cancelled on failure.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task SelectParallelOrdered_PropagatesFailureAndCancelsOtherWorkers()
    {
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in RangeAsync(4).SelectParallelOrdered(
                degreeOfParallelism: 2,
                async (item, ct) =>
                {
                    if (item == 0)
                    {
                        siblingStarted.TrySetResult();
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        }
                        catch (OperationCanceledException)
                        {
                            siblingCancelled.TrySetResult();
                            throw;
                        }
                    }

                    if (item == 1)
                    {
                        await siblingStarted.Task.WaitAsync(ct);
                        throw new InvalidOperationException("worker boom");
                    }

                    return item;
                },
                TestContext.CancellationToken))
            {
            }
        });

        Assert.AreEqual("worker boom", ex.Message);
        await siblingCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
    }

    // Fails if breaking out of await foreach leaves the producer running instead of cancelling it.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task SelectParallelOrdered_CancelsProducerWhenConsumerStopsEarly()
    {
        var producerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> InfiniteSource([EnumeratorCancellation] CancellationToken ct = default)
        {
            var i = 0;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return i++;
                    await Task.Yield();
                }
            }
            finally
            {
                producerCancelled.TrySetResult();
            }
        }

        var taken = new List<int>();
        await foreach (var value in InfiniteSource(TestContext.CancellationToken).SelectParallelOrdered(
            degreeOfParallelism: 2,
            static (item, _) => ValueTask.FromResult(item * 2),
            TestContext.CancellationToken))
        {
            taken.Add(value);
            if (taken.Count == 3)
            {
                break;
            }
        }

        Assert.AreSequenceEqual([0, 2, 4], taken);
        await producerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
    }

    // Fails if SelectParallel runs items sequentially instead of concurrently across workers.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task SelectParallel_RunsWorkersConcurrently()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var results = new List<int>();
        await foreach (var value in RangeAsync(2).SelectParallel(
            degreeOfParallelism: 2,
            async (item, ct) =>
            {
                if (item == 0)
                {
                    firstEntered.TrySetResult();
                    await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    secondEntered.TrySetResult();
                    await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }

                return item;
            },
            TestContext.CancellationToken))
        {
            results.Add(value);
        }

        Assert.AreSequenceEqual([0, 1], results.Order());
    }

    // Bug caught: "no limit" that passes the check and fails at the first element with an error about something else.
    [TestMethod]
    public void TooManyWorkers_AreRefusedAtTheCall()
    {
        var unordered = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => RangeAsync(1).SelectParallel(int.MaxValue, static (item, _) => ValueTask.FromResult(item), TestContext.CancellationToken));
        var ordered = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => RangeAsync(1).SelectParallelOrdered(int.MaxValue, static (item, _) => ValueTask.FromResult(item), TestContext.CancellationToken));

        Assert.AreEqual("degreeOfParallelism", unordered.ParamName);
        Assert.AreEqual("degreeOfParallelism", ordered.ParamName);
    }

    // Bug caught: a throwing token callback hides the source exception or lets the loop end while a selector still runs.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task ACallbackThatThrows_WhenSourceFails_KeepsSourceExceptionAndWaitsForSelector()
    {
        var (results, release) = await StartSelectParallelWithThrowingCallbackAsync(sourceFails: true);

        var stopping = results.MoveNextAsync().AsTask();
        await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.CancellationToken));
        var stoppedBeforeTheSelector = stopping.IsCompleted;
        release.SetResult();
        var stopped = stopping.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);

        Assert.IsFalse(stoppedBeforeTheSelector);
        Assert.AreEqual("source boom", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => stopped)).Message);
        await results.DisposeAsync();
    }

    // Bug caught: a throwing token callback makes DisposeAsync throw on early consumer stop or return while a selector still runs.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task ACallbackThatThrows_WhenConsumerStopsEarly_WaitsForSelectorWithoutThrowing()
    {
        var (results, release) = await StartSelectParallelWithThrowingCallbackAsync(sourceFails: false);

        var stopping = results.DisposeAsync().AsTask();
        await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.CancellationToken));
        var stoppedBeforeTheSelector = stopping.IsCompleted;
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);

        Assert.IsFalse(stoppedBeforeTheSelector);
    }

    private async Task<(IAsyncEnumerator<int> Results, TaskCompletionSource Release)> StartSelectParallelWithThrowingCallbackAsync(
        bool sourceFails)
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> Source()
        {
            yield return 0;
            yield return 1;
            await running.Task;
            if (sourceFails)
            {
                throw new InvalidOperationException("source boom");
            }
        }

        var results = Source().SelectParallel(
            degreeOfParallelism: 2,
            async (item, token) =>
            {
                if (item == 1)
                {
                    await using var registration = token.Register(static () => throw new InvalidOperationException("callback boom"));
                    running.SetResult();
                    await release.Task;
                }

                return item;
            },
            TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await results.MoveNextAsync());
        await running.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        return (results, release);
    }

    private static async IAsyncEnumerable<int> RangeAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return i;
            await Task.Yield();
        }
    }
}
