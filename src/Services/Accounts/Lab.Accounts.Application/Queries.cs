using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;
using Lab.Resilience;

namespace Lab.Accounts.Application;

/// <summary>Eventually consistent reads, served from the projections. Never use these to validate a rule.</summary>
public interface IAccountQueries
{
    Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct);

    Task<AccountReadModel?> GetStatementAsync(Guid accountId, CancellationToken ct);

    Task<MonthlySpending?> GetSpendingAsync(Guid accountId, string month, CancellationToken ct);

    Task<IReadOnlyList<HolderAccount>> ListForHolderAsync(Guid holderId, CancellationToken ct);
}

/// <summary>
/// Concurrent misses for the same account in one process share a single read of the read model through <see cref="HotReadFlights"/>;
/// the coalescing is per process, so each replica still reads once per key on its own.
/// </summary>
public sealed class HotReadFlights
{
    public SingleFlight<Guid, AccountView?> Flights { get; } = new();
}

public sealed class AccountQueries(
    IReadModelStore<AccountReadModel> accounts,
    IReadModelStore<MonthlySpending> spending,
    IReadModelStore<HolderAccount> holders,
    FailOpenHotReadCache cache,
    IReadModelStore<ShardTotal>? shards = null,
    HotReadFlights? flights = null) : IAccountQueries
{
    private readonly SingleFlight<Guid, AccountView?> _flights = (flights ?? new HotReadFlights()).Flights;

    /// <summary>A hot account is never cached, because its balance also depends on the shard projection; its view is assembled on every read.</summary>
    public async Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        var cached = await cache.TryGetAsync(accountId, ct);
        if (cached is not null)
        {
            return cached;
        }

        return await _flights.RunAsync(accountId, token => LoadAsync(accountId, token), ct);
    }

    private async Task<AccountView?> LoadAsync(Guid accountId, CancellationToken ct)
    {
        var m = await accounts.GetAsync(accountId.ToString(), ct);
        if (m is null)
        {
            return null;
        }

        var view = AccountReadModelViews.Of(m);
        if (m.Swept is { } swept && shards is not null)
        {
            return view with { Balance = m.Balance + await PendingAsync(accountId, swept, ct) };
        }

        await cache.TrySetAsync(view, ct);
        return view;
    }

    /// <summary>
    /// Two projections feed this, and either can be ahead. Taking the larger of what the shard received and what was swept from it counts
    /// every credit at most once, so a lagging read is low, never high.
    /// </summary>
    private async Task<decimal> PendingAsync(Guid accountId, decimal[] swept, CancellationToken ct)
    {
        var totals = await shards!.ListAsync($"{accountId}.", ct);
        return totals.Where(t => t.Shard < swept.Length).Sum(t => Math.Max(0m, t.Credited - swept[t.Shard]));
    }

    public Task<AccountReadModel?> GetStatementAsync(Guid accountId, CancellationToken ct) =>
        accounts.GetAsync(accountId.ToString(), ct);

    public Task<MonthlySpending?> GetSpendingAsync(Guid accountId, string month, CancellationToken ct) =>
        spending.GetAsync($"{accountId}:{month}", ct);

    public Task<IReadOnlyList<HolderAccount>> ListForHolderAsync(Guid holderId, CancellationToken ct) =>
        holders.ListAsync($"{holderId}:", ct);
}

public sealed record BalanceAt(decimal Balance, long EventsApplied);

/// <summary>Strongly consistent reads straight from the event store: the source of truth.</summary>
public interface IAccountLedger
{
    Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct);

    Task<BalanceAt?> GetBalanceAtAsync(Guid accountId, DateTimeOffset at, CancellationToken ct);
}

public sealed class AccountLedger(IAggregateRepository<Account, Guid> repository, IEventStore store, HotAccounts? hot = null) : IAccountLedger
{
    public async Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        var a = await repository.LoadAsync(accountId, ct);
        if (a is null)
        {
            return null;
        }

        var balance = a.IsHot && hot is not null ? (await hot.ViewAsync(a, ct))!.Balance : a.Balance;
        return new AccountView(a.Id, a.HolderId, a.Currency, balance, a.Version, a.TenantId);
    }

    /// <summary>Time travel: replays only the events that had happened by the given instant.</summary>
    public async Task<BalanceAt?> GetBalanceAtAsync(Guid accountId, DateTimeOffset at, CancellationToken ct)
    {
        var events = await store.ReadStreamAsync(StreamId.For(ServiceCollectionExtensions.StreamCategory, accountId), 0, ct);
        if (events.Count == 0)
        {
            return null;
        }

        var visible = events.Select(e => e.Data).Where(e => e.OccurredAt <= at).ToList();
        if (visible.Count == 0)
        {
            return new BalanceAt(0m, 0);
        }

        var account = Account.FromHistory(visible);
        if (!account.IsHot)
        {
            return new BalanceAt(account.Balance, visible.Count);
        }

        var pending = 0m;
        var applied = visible.Count;
        for (var k = 0; k < account.HotShards; k++)
        {
            var credits = (await store.ReadStreamAsync(StreamId.For(HotShardRouter.StreamCategory, AccountShard.IdOf(accountId, k)), 0, ct))
                .Select(e => e.Data).OfType<AccountShardCredited>().Where(c => c.OccurredAt <= at).ToList();
            pending += credits.Sum(c => c.Amount.ToMajor()) - account.SweptTotal[k];
            applied += credits.Count;
        }

        return new BalanceAt(account.Balance + pending, applied);
    }
}
