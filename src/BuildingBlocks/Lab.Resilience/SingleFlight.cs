using System.Collections.Concurrent;

namespace Lab.Resilience;

/// <summary>
/// Coalesces concurrent loads of the same key inside one process: the first caller starts the load and every caller that arrives while it
/// runs awaits the same result. A failed load reaches every waiter and is forgotten, so the next call loads again. A waiter that cancels
/// stops waiting, but the shared load keeps running for the others and is never cancelled by a single caller.
/// </summary>
public sealed class SingleFlight<TKey, TValue>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Task<TValue>> _flights;

    public SingleFlight(IEqualityComparer<TKey>? comparer = null) => _flights = new(comparer);

    public int InFlight => _flights.Count;

    public Task<TValue> RunAsync(TKey key, Func<CancellationToken, Task<TValue>> load, CancellationToken ct)
    {
        while (true)
        {
            if (_flights.TryGetValue(key, out var running))
            {
                return running.WaitAsync(ct);
            }

            var flight = new TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_flights.TryAdd(key, flight.Task))
            {
                _ = LoadAsync(key, flight, load);
                return flight.Task.WaitAsync(ct);
            }
        }
    }

    private async Task LoadAsync(TKey key, TaskCompletionSource<TValue> flight, Func<CancellationToken, Task<TValue>> load)
    {
        TValue value;
        try
        {
            value = await load(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _flights.TryRemove(new KeyValuePair<TKey, Task<TValue>>(key, flight.Task));
            flight.TrySetException(ex);
            return;
        }

        _flights.TryRemove(new KeyValuePair<TKey, Task<TValue>>(key, flight.Task));
        flight.TrySetResult(value);
    }
}

/// <summary>Spreads expiry times around the configured TTL, so keys written together do not all expire in the same instant.</summary>
public static class TtlJitter
{
    public const double DefaultSpread = 0.2;

    /// <summary>Returns a TTL drawn uniformly from [ttl × (1 − spread), ttl × (1 + spread)). A spread of zero returns the TTL unchanged.</summary>
    public static TimeSpan Apply(TimeSpan ttl, double spread, Random? random = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(spread);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(spread, 1.0);
        if (spread == 0 || ttl <= TimeSpan.Zero)
        {
            return ttl;
        }

        var lowest = (long)Math.Ceiling(ttl.Ticks * (1 - spread));
        var highest = Math.Max(lowest, (long)Math.Floor(ttl.Ticks * (1 + spread)) - 1);
        var factor = 1 + (spread * ((2 * (random ?? Random.Shared).NextDouble()) - 1));
        return TimeSpan.FromTicks(Math.Clamp((long)(ttl.Ticks * factor), lowest, highest));
    }
}
