using Lab.SharedKernel;

namespace Lab.Identity;

public sealed record HashingGateSettings(int MaxConcurrent, int MaxQueued, TimeSpan QueueWait, int RetryAfterSeconds)
{
    public const long DefaultMemoryBudgetBytes = 512L * 1024 * 1024;
    public static readonly TimeSpan DefaultQueueWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How many Argon2id hashes may run at once: no more than the cores, because each hash keeps a core busy for its whole run,
    /// and no more than the memory budget divided by the memory one hash fills. Never less than one.
    /// </summary>
    public static int SlotsFor(int processorCount, long memoryBudgetBytes, Argon2Parameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var byMemory = memoryBudgetBytes / (parameters.MemoryKiB * 1024L);
        return (int)Math.Max(1, Math.Min(Math.Max(1, processorCount), byMemory));
    }

    public static HashingGateSettings For(Argon2Parameters parameters, int processorCount, long memoryBudgetBytes)
    {
        var slots = SlotsFor(processorCount, memoryBudgetBytes, parameters);
        return new HashingGateSettings(slots, slots * 4, DefaultQueueWait, 1);
    }

    public bool IsValid => MaxConcurrent >= 1 && MaxQueued >= 0 && QueueWait >= TimeSpan.Zero && RetryAfterSeconds >= 1;
}

/// <summary>
/// A bulkhead for password hashing. Argon2id is CPU and memory work: awaiting it frees no thread, so a burst of logins that all hash at once
/// would take every pool thread and every megabyte the parameters ask for. The gate lets MaxConcurrent hashes run, parks up to MaxQueued callers
/// for at most QueueWait, and refuses the rest at once with a retryable 503 instead of letting them pile up.
/// </summary>
public sealed class HashingGate : IDisposable
{
    public const string SaturatedCode = "identity.hashing_saturated";

    private readonly HashingGateSettings _settings;
    private readonly SemaphoreSlim _slots;
    private int _queued;
    private int _running;
    private int _peakRunning;
    private long _refused;

    public HashingGate(HashingGateSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.IsValid)
        {
            throw new ArgumentException("The hashing gate needs MaxConcurrent >= 1, MaxQueued >= 0, QueueWait >= 0 and RetryAfterSeconds >= 1.", nameof(settings));
        }

        _settings = settings;
        _slots = new SemaphoreSlim(settings.MaxConcurrent, settings.MaxConcurrent);
    }

    public HashingGateSettings Settings => _settings;

    public int Running => Volatile.Read(ref _running);

    public int Queued => Volatile.Read(ref _queued);

    public int PeakRunning => Volatile.Read(ref _peakRunning);

    public long Refused => Interlocked.Read(ref _refused);

    public async Task<Result<T>> RunAsync<T>(Func<T> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (!_slots.Wait(0, CancellationToken.None))
        {
            if (Interlocked.Increment(ref _queued) > _settings.MaxQueued)
            {
                Interlocked.Decrement(ref _queued);
                return Saturated();
            }

            bool entered;
            try
            {
                entered = await _slots.WaitAsync(_settings.QueueWait, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _queued);
            }

            if (!entered)
            {
                return Saturated();
            }
        }

        var running = Interlocked.Increment(ref _running);
        try
        {
            RaisePeak(running);
            return work();
        }
        finally
        {
            Interlocked.Decrement(ref _running);
            _slots.Release();
        }
    }

    public void Dispose() => _slots.Dispose();

    private Error Saturated()
    {
        Interlocked.Increment(ref _refused);
        return new Error(SaturatedCode, "Too many sign-ins are being checked right now. Nothing was changed, so try again after the time in the Retry-After header.", ErrorType.Unavailable)
        {
            RetryAfter = TimeSpan.FromSeconds(_settings.RetryAfterSeconds),
        };
    }

    private void RaisePeak(int running)
    {
        var peak = Volatile.Read(ref _peakRunning);
        while (running > peak)
        {
            var seen = Interlocked.CompareExchange(ref _peakRunning, running, peak);
            if (seen == peak)
            {
                return;
            }

            peak = seen;
        }
    }
}
