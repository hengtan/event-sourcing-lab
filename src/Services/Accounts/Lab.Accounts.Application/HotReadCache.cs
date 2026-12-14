using System.Collections.Concurrent;
using Lab.Resilience;
using Lab.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Lab.Accounts.Application;

/// <summary>Each accepted write lives for <see cref="Ttl"/> spread by ± <see cref="TtlJitter"/> (a fraction, 0.2 by default), so entries written together expire apart.</summary>
public sealed record HotReadCacheOptions(TimeSpan Ttl, TimeSpan OperationTimeout, TimeSpan BreakerOpenFor, int FailuresToOpen = 3, int MaxEntries = 10_000, double TtlJitter = Lab.Resilience.TtlJitter.DefaultSpread)
{
    public TimeSpan NextTtl() => Lab.Resilience.TtlJitter.Apply(Ttl, TtlJitter);

    public static HotReadCacheOptions Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
}

public interface IHotReadCache
{
    Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct);

    Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct);
}

public sealed class InMemoryHotReadCache(HotReadCacheOptions options, TimeProvider clock) : IHotReadCache
{
    private sealed record Entry(AccountView View, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    public int Count => _entries.Count;

    public Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        if (_entries.TryGetValue(accountId, out var entry))
        {
            if (entry.ExpiresAt > clock.GetUtcNow())
            {
                return Task.FromResult<AccountView?>(entry.View);
            }

            _entries.TryRemove(new KeyValuePair<Guid, Entry>(accountId, entry));
        }

        return Task.FromResult<AccountView?>(null);
    }

    public Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct)
    {
        MakeRoom(view.AccountId);
        var now = clock.GetUtcNow();
        var stored = false;
        _entries.AddOrUpdate(
            view.AccountId,
            _ =>
            {
                stored = true;
                return new Entry(view, now + options.NextTtl());
            },
            (_, current) =>
            {
                stored = current.ExpiresAt <= now || view.Version > current.View.Version;
                return stored ? new Entry(view, now + options.NextTtl()) : current;
            });
        return Task.FromResult(stored);
    }

    private void MakeRoom(Guid incoming)
    {
        if (_entries.Count < options.MaxEntries || _entries.ContainsKey(incoming))
        {
            return;
        }

        var now = clock.GetUtcNow();
        foreach (var expired in _entries.Where(e => e.Value.ExpiresAt <= now).Select(e => e.Key).ToList())
        {
            _entries.TryRemove(expired, out _);
        }

        if (_entries.Count >= options.MaxEntries)
        {
            var victim = _entries.OrderBy(e => e.Value.ExpiresAt).Select(e => e.Key).FirstOrDefault();
            _entries.TryRemove(victim, out _);
        }
    }
}

public sealed class FailOpenHotReadCache
{
    private readonly IHotReadCache _inner;
    private readonly HotReadCacheOptions _options;
    private readonly ILogger<FailOpenHotReadCache> _logger;
    private readonly CircuitBreaker _breaker;

    public FailOpenHotReadCache(IHotReadCache inner, HotReadCacheOptions options, TimeProvider clock, ILogger<FailOpenHotReadCache> logger)
    {
        _inner = inner;
        _options = options;
        _logger = logger;
        _breaker = new CircuitBreaker("hot-read-cache", options.FailuresToOpen, options.BreakerOpenFor, clock);
    }

    public CircuitState State => _breaker.State;

    public async Task<AccountView?> TryGetAsync(Guid accountId, CancellationToken ct)
    {
        var outcome = await GuardedAsync(
            token => _inner.GetAsync(accountId, token).WaitAsync(_options.OperationTimeout, token), "read", ct);
        LabMetrics.HotCacheRead(outcome.Bypassed ? "bypassed" : outcome.Failed ? "error" : outcome.Value is null ? "miss" : "hit");
        return outcome.Value;
    }

    public async Task TrySetAsync(AccountView view, CancellationToken ct) =>
        await GuardedAsync(token => _inner.SetIfNewerAsync(view, token).WaitAsync(_options.OperationTimeout, token), "write", ct);

    private readonly record struct Outcome<T>(T? Value, bool Failed, bool Bypassed);

    private async Task<Outcome<T>> GuardedAsync<T>(Func<CancellationToken, Task<T>> operation, string name, CancellationToken ct)
    {
        try
        {
            return new Outcome<T>(await _breaker.ExecuteAsync(operation, ex => !ct.IsCancellationRequested || ex is not OperationCanceledException, ct), false, false);
        }
        catch (BrokenCircuitException)
        {
            return new Outcome<T>(default, false, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hot read cache {Operation} failed; the read model answers instead.", name);
            return new Outcome<T>(default, true, false);
        }
    }
}
