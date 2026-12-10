using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;

namespace Lab.Accounts.Application;

/// <summary>Eventually consistent reads, served from the projections. Never use these to validate a rule.</summary>
public interface IAccountQueries
{
    Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct);

    Task<AccountReadModel?> GetStatementAsync(Guid accountId, CancellationToken ct);

    Task<MonthlySpending?> GetSpendingAsync(Guid accountId, string month, CancellationToken ct);

    Task<IReadOnlyList<HolderAccount>> ListForHolderAsync(Guid holderId, CancellationToken ct);
}

public sealed class AccountQueries(
    IReadModelStore<AccountReadModel> accounts,
    IReadModelStore<MonthlySpending> spending,
    IReadModelStore<HolderAccount> holders,
    FailOpenHotReadCache cache) : IAccountQueries
{
    public async Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        var cached = await cache.TryGetAsync(accountId, ct);
        if (cached is not null)
        {
            return cached;
        }

        var m = await accounts.GetAsync(accountId.ToString(), ct);
        if (m is null)
        {
            return null;
        }

        var view = AccountReadModelViews.Of(m);
        await cache.TrySetAsync(view, ct);
        return view;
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

public sealed class AccountLedger(IAggregateRepository<Account, Guid> repository, IEventStore store) : IAccountLedger
{
    public async Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        var a = await repository.LoadAsync(accountId, ct);
        return a is null ? null : new AccountView(a.Id, a.HolderId, a.Currency, a.Balance, a.Version, a.TenantId);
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
        return visible.Count == 0 ? new BalanceAt(0m, 0) : new BalanceAt(Account.FromHistory(visible).Balance, visible.Count);
    }
}
