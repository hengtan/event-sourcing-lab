using Lab.EventSourcing;
using Lab.Projections;

namespace Lab.Accounts.Application;

public sealed class AccountReadModelProjection(IReadModelStore<AccountReadModel> store) : IProjection
{
    public const string ProjectionName = "accounts-read-model";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    public Task ApplyAsync(SubscribedEvent e, CancellationToken ct) =>
        store.ApplyAsync(Name, e.Position, AccountKeys.IdOf(e.Stream), current => AccountProjector.Apply(current, e), ct);

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
}

public sealed class MonthlySpendingProjection(IReadModelStore<MonthlySpending> store) : IProjection
{
    public const string ProjectionName = "accounts-monthly-spending";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    public Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
    {
        if (!SpendingProjector.TryGetDebit(e.Data, out var amount, out var at))
        {
            return store.CheckpointAsync(Name, e.Position, ct);
        }

        var accountId = AccountKeys.IdOf(e.Stream);
        return store.ApplyAsync(
            Name, e.Position, SpendingProjector.KeyFor(accountId, at),
            current => SpendingProjector.Apply(current, accountId, at, amount), ct);
    }

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
}
