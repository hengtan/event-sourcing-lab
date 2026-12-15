namespace Lab.Providers.Fx;

public enum FakeFxBehavior
{
    Answer,
    Fail,
    Hang,
}

/// <summary>
/// A provider that stands in for a remote FX desk. It waits for <paramref name="latency"/> without holding a thread, the way a socket read does,
/// then answers with a fixed table of rates, fails, or never answers at all. The wait honors cancellation, so a timeout really stops it.
/// </summary>
public sealed class FakeFxProvider(
    string name, IReadOnlyDictionary<string, long> ratesMicros, TimeSpan latency, TimeProvider time, FakeFxBehavior behavior = FakeFxBehavior.Answer)
    : IFxQuoteProvider
{
    private int _calls;
    private int _cancelled;

    public string Name => name;

    public int Calls => Volatile.Read(ref _calls);

    public int Cancelled => Volatile.Read(ref _cancelled);

    public static string Pair(string from, string to) => $"{from}/{to}";

    public async Task<FxQuote> QuoteAsync(string from, string to, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        try
        {
            await Task.Delay(behavior == FakeFxBehavior.Hang ? Timeout.InfiniteTimeSpan : latency, time, ct);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _cancelled);
            throw;
        }

        if (behavior == FakeFxBehavior.Fail)
        {
            throw new ProviderUnavailableException($"{name} answered 503.");
        }

        return ratesMicros.TryGetValue(Pair(from, to), out var rate)
            ? new FxQuote(name, from, to, rate, time.GetUtcNow())
            : throw new ProviderRejectedException("PAIR_NOT_QUOTED", $"{name} does not quote {Pair(from, to)}.");
    }
}
