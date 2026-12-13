using Lab.Projections;

namespace Lab.Accounts.Application;

public sealed record ReadYourWritesOptions(TimeSpan MaxWait, TimeSpan RetryAfter)
{
    public static ReadYourWritesOptions Default { get; } = new(TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(1));
}

public sealed record FreshRead(AccountReadModel? Model, bool CaughtUp);

/// <summary>
/// Read-your-writes on the projection. The caller names the stream revision its write produced, and the read waits until the
/// read model reaches it. The wait listens to the change notification the projection already publishes, so nothing polls,
/// and it never lasts longer than <see cref="ReadYourWritesOptions.MaxWait"/>.
/// </summary>
public sealed class FreshReads(IReadModelStore<AccountReadModel> store, IAccountChangeNotifier notifier, ReadYourWritesOptions options, TimeProvider time)
{
    public ReadYourWritesOptions Options => options;

    public async Task<FreshRead> WaitForAsync(Guid accountId, long minRevision, CancellationToken ct)
    {
        using var subscription = notifier.Subscribe(accountId);
        var model = await store.GetAsync(accountId.ToString(), ct);
        if (model is not null && model.Version >= minRevision)
        {
            return new FreshRead(model, true);
        }

        using var bound = new CancellationTokenSource(options.MaxWait, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        try
        {
            await foreach (var change in subscription.ReadAllAsync(linked.Token))
            {
                if (change.Revision >= minRevision)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        model = await store.GetAsync(accountId.ToString(), ct);
        return new FreshRead(model, model is not null && model.Version >= minRevision);
    }
}
