using Lab.SharedKernel;

namespace Lab.Providers.Fx;

public enum FxProviderStatus
{
    Quoted,
    TimedOut,
    Failed,
    NotQuoted,
}

public sealed record FxProviderOutcome(string Provider, FxProviderStatus Status, long? RateMicros, TimeSpan Elapsed);

public sealed record BestFxQuote(
    string From, string To, long AmountMinor, long ConvertedMinor, FxQuote Best, IReadOnlyList<FxProviderOutcome> Outcomes, TimeSpan Elapsed);

/// <summary>
/// Asks every provider at the same time and keeps the best rate. Each call gets its own deadline, so a slow provider costs at most that deadline
/// and a broken one costs nothing beyond its own answer. The deadline is enforced on the wait itself, so a provider that ignores its cancellation token
/// or throws something unexpected is still reported as timed_out or failed instead of stalling or failing the whole quote.
/// The total wait is the slowest call that finishes or the deadline, never the sum of the calls.
/// </summary>
public sealed class FxQuoteBroker
{
    public const string InvalidPairCode = "fx.invalid_pair";
    public const string InvalidAmountCode = "fx.invalid_amount";
    public const string NoQuoteCode = "fx.no_quote";
    public const string TooLargeCode = "fx.amount_too_large";

    private readonly IFxQuoteProvider[] _providers;
    private readonly TimeSpan _perProviderTimeout;
    private readonly TimeProvider _time;

    public FxQuoteBroker(IEnumerable<IFxQuoteProvider> providers, TimeSpan perProviderTimeout, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToArray();
        if (_providers.Length == 0)
        {
            throw new ArgumentException("The broker needs at least one provider.", nameof(providers));
        }

        if (perProviderTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(perProviderTimeout), "The per-provider timeout must be positive.");
        }

        _perProviderTimeout = perProviderTimeout;
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public TimeSpan PerProviderTimeout => _perProviderTimeout;

    public IReadOnlyList<string> Providers => _providers.Select(p => p.Name).ToArray();

    public async Task<Result<BestFxQuote>> QuoteAsync(string? from, string? to, long amountMinor, CancellationToken ct)
    {
        if (!Currency.TryFrom(from, out var source) || !Currency.TryFrom(to, out var target) || source == target)
        {
            return Error.Validation(InvalidPairCode, "Send two different supported ISO 4217 currency codes in from and to.");
        }

        if (amountMinor <= 0)
        {
            return Error.Validation(InvalidAmountCode, "The amount must be a positive number of minor units.");
        }

        var started = _time.GetTimestamp();
        var outcomes = await Task.WhenAll(_providers.Select(p => AskAsync(p, source.Code, target.Code, ct)));
        ct.ThrowIfCancellationRequested();
        var elapsed = _time.GetElapsedTime(started);

        var best = outcomes
            .Where(o => o.Quote is not null)
            .Select(o => o.Quote!)
            .OrderByDescending(q => q.RateMicros)
            .ThenBy(q => q.Provider, StringComparer.Ordinal)
            .FirstOrDefault();
        var summary = outcomes.Select(o => o.Outcome).ToArray();
        if (best is null)
        {
            return new Error(NoQuoteCode, "No FX provider answered in time. Nothing was quoted, so ask again after the time in the Retry-After header.", ErrorType.Unavailable)
            {
                RetryAfter = TimeSpan.FromSeconds(1),
            };
        }

        return FxRate.Convert(amountMinor, source, target, best.RateMicros) is { } converted
            ? new BestFxQuote(source.Code, target.Code, amountMinor, converted, best, summary, elapsed)
            : Error.Validation(TooLargeCode, "The converted amount does not fit in the ledger's integer range.");
    }

    private async Task<(FxProviderOutcome Outcome, FxQuote? Quote)> AskAsync(IFxQuoteProvider provider, string from, string to, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        using var deadline = new CancellationTokenSource(_perProviderTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        Task<FxQuote> call;
        try
        {
            call = provider.QuoteAsync(from, to, linked.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Outcome(provider, FxProviderStatus.Failed, started);
        }

        try
        {
            var quote = await call.WaitAsync(_perProviderTimeout, _time, ct);
            if (quote is null || quote.RateMicros <= 0 || quote.From != from || quote.To != to)
            {
                return Outcome(provider, FxProviderStatus.Failed, started);
            }

            return (new FxProviderOutcome(provider.Name, FxProviderStatus.Quoted, quote.RateMicros, _time.GetElapsedTime(started)), quote with { Provider = provider.Name });
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && deadline.IsCancellationRequested && !ct.IsCancellationRequested))
        {
            return Outcome(provider, FxProviderStatus.TimedOut, started);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Outcome(provider, FxProviderStatus.Failed, started);
        }
        catch (ProviderRejectedException)
        {
            return Outcome(provider, FxProviderStatus.NotQuoted, started);
        }
        catch (Exception)
        {
            return Outcome(provider, FxProviderStatus.Failed, started);
        }
        finally
        {
            if (!call.IsCompleted)
            {
                // The wait ended before the provider did. Cancel it here, while the linked source is still alive, so the call stops instead of running on.
                linked.Cancel();
                Observe(call);
            }
        }
    }

    private (FxProviderOutcome Outcome, FxQuote? Quote) Outcome(IFxQuoteProvider provider, FxProviderStatus status, long started) =>
        (new FxProviderOutcome(provider.Name, status, null, _time.GetElapsedTime(started)), null);

    private static void Observe(Task call) =>
        _ = call.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
