using System.Collections.Concurrent;

namespace Lab.TestSupport;

/// <summary>
/// Samples a value over and over on the thread pool while a concurrent workload runs. <see cref="FirstSample"/> completes once a sample is
/// taken, so a test can hold back part of its workload until then: that makes "the checker looked at least once while the work was in
/// flight" true by construction, instead of depending on the scheduler starting the loop before a fast workload ends.
/// </summary>
public sealed class BackgroundSampler<T> : IAsyncDisposable
{
    private readonly ConcurrentQueue<T> samples = new();
    private readonly TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;

    private BackgroundSampler(Func<Task<T>> sample, TimeSpan interval) => loop = Task.Run(() => RunAsync(sample, interval));

    public static BackgroundSampler<T> Start(Func<Task<T>> sample, TimeSpan interval = default) => new(sample, interval);

    public Task FirstSample => first.Task;

    public int Count => samples.Count;

    public async Task RunAfterFirstSampleAsync(Func<Task> operation)
    {
        await FirstSample;
        await operation();
    }

    public async Task<IReadOnlyList<T>> StopAsync()
    {
        await stop.CancelAsync();
        await loop;
        return [.. samples];
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await loop;
        }
        catch (Exception) when (loop.IsFaulted)
        {
        }

        stop.Dispose();
    }

    private async Task RunAsync(Func<Task<T>> sample, TimeSpan interval)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                samples.Enqueue(await sample());
                first.TrySetResult();
                if (interval > TimeSpan.Zero)
                {
                    await Task.Delay(interval, CancellationToken.None);
                }
                else
                {
                    await Task.Yield();
                }
            }

            first.TrySetCanceled();
        }
        catch (Exception e)
        {
            first.TrySetException(e);
            throw;
        }
    }
}
