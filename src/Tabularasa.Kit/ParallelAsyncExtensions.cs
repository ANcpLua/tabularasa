using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Tabularasa.Kit;

/// <summary>Chunking and bounded-memory parallel pipelines over <see cref="IAsyncEnumerable{T}" />.</summary>
public static class ParallelAsyncExtensions
{
    /// <summary>Splits an async sequence into fixed-size blocks (the last block may be smaller).</summary>
    public static IAsyncEnumerable<IReadOnlyList<T>> Chunked<T>(
        this IAsyncEnumerable<T> source, int size, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);

        return Core(source, size, cancellationToken);

        static async IAsyncEnumerable<IReadOnlyList<T>> Core(
            IAsyncEnumerable<T> source, int size, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var buffer = new List<T>(size);
            await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                buffer.Add(item);
                if (buffer.Count == size)
                {
                    yield return buffer.ToArray();
                    buffer.Clear();
                }
            }

            if (buffer.Count > 0)
            {
                yield return buffer.ToArray();
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="selector" /> on up to <paramref name="degreeOfParallelism" /> concurrent workers,
    /// yielding results in completion order.
    /// </summary>
    public static IAsyncEnumerable<TResult> SelectParallel<TSource, TResult>(
        this IAsyncEnumerable<TSource> source,
        int degreeOfParallelism,
        Func<TSource, CancellationToken, ValueTask<TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(degreeOfParallelism);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(degreeOfParallelism, int.MaxValue / 2); // the buffers hold twice as many

        return Core(source, degreeOfParallelism, selector, cancellationToken);

        static async IAsyncEnumerable<TResult> Core(
            IAsyncEnumerable<TSource> source,
            int degreeOfParallelism,
            Func<TSource, CancellationToken, ValueTask<TResult>> selector,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var capacity = degreeOfParallelism * 2;
            var input = Channel.CreateBounded<TSource>(new BoundedChannelOptions(capacity)
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            var output = Channel.CreateBounded<TResult>(new BoundedChannelOptions(capacity)
            {
                SingleWriter = false,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });

            Exception? failure = null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = cts.Token;

            async Task RecordFailureAsync(Exception ex)
            {
                if (ex is OperationCanceledException && token.IsCancellationRequested)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref failure, ex, null) is null)
                {
                    try
                    {
                        await cts.CancelAsync().ConfigureAwait(false);
                    }
                    catch (AggregateException)
                    {
                        // From callbacks on the token. The caller gets the first failure, the reason for the cancellation.
                    }
                }
            }

            var producer = Task.Run(async () =>
            {
                try
                {
                    await foreach (var item in source.WithCancellation(token).ConfigureAwait(false))
                    {
                        await input.Writer.WriteAsync(item, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    await RecordFailureAsync(ex).ConfigureAwait(false);
                }
                finally
                {
                    input.Writer.TryComplete(failure);
                }
            }, CancellationToken.None);

            var workers = new Task[degreeOfParallelism];
            for (var w = 0; w < degreeOfParallelism; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    try
                    {
                        while (await input.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                        {
                            while (input.Reader.TryRead(out var item))
                            {
                                var result = await selector(item, token).ConfigureAwait(false);
                                await output.Writer.WriteAsync(result, token).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        await RecordFailureAsync(ex).ConfigureAwait(false);
                    }
                }, CancellationToken.None);
            }

            var completion = CompleteOutputAsync();

            try
            {
                while (await output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (output.Reader.TryRead(out var item))
                    {
                        yield return item;
                    }
                }
            }
            finally
            {
                try
                {
                    await cts.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    // A callback on the token can throw. The workers are waited for all the same.
                    try
                    {
                        await completion.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }

            async Task CompleteOutputAsync()
            {
                try
                {
                    await Task.WhenAll([producer, .. workers]).ConfigureAwait(false);
                }
                finally
                {
                    output.Writer.TryComplete(failure);
                }
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="selector" /> concurrently while yielding results in original source order.
    /// At most twice <paramref name="degreeOfParallelism" /> items are in flight or waiting, so one slow item
    /// pauses the source instead of filling memory.
    /// </summary>
    public static IAsyncEnumerable<TResult> SelectParallelOrdered<TSource, TResult>(
        this IAsyncEnumerable<TSource> source,
        int degreeOfParallelism,
        Func<TSource, CancellationToken, ValueTask<TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(degreeOfParallelism);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(degreeOfParallelism, int.MaxValue / 2); // the buffers hold twice as many

        return CoreOrdered(source, degreeOfParallelism, selector, cancellationToken);

        static async IAsyncEnumerable<TResult> CoreOrdered(
            IAsyncEnumerable<TSource> source,
            int degreeOfParallelism,
            Func<TSource, CancellationToken, ValueTask<TResult>> selector,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Each element takes a place before being read from the source and returns it once yielded in order.
            using var places = new SemaphoreSlim(degreeOfParallelism * 2);
            var finished = Numbered(source, places, CancellationToken.None).SelectParallel(
                degreeOfParallelism,
                async (entry, token) =>
                    (entry.Index, Result: await selector(entry.Item, token).ConfigureAwait(false)),
                cancellationToken);

            var waiting = new Dictionary<long, TResult>();
            var nextIndex = 0L;
            await foreach (var (index, result) in finished.ConfigureAwait(false))
            {
                waiting.Add(index, result);
                while (waiting.TryGetValue(nextIndex, out var next))
                {
                    waiting.Remove(nextIndex);
                    nextIndex++;
                    places.Release();
                    yield return next;
                }
            }
        }

        static async IAsyncEnumerable<(long Index, TSource Item)> Numbered(
            IAsyncEnumerable<TSource> source,
            SemaphoreSlim places,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await using var enumerator = source.GetAsyncEnumerator(cancellationToken);
            var index = 0L;
            while (true)
            {
                await places.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }

                yield return (index, enumerator.Current);
                index++;
            }
        }
    }
}
