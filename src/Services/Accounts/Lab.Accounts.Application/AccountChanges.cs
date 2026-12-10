using System.Threading.Channels;

namespace Lab.Accounts.Application;

public sealed record AccountChange(Guid AccountId, decimal Balance, string Currency, long Revision, DateTimeOffset OccurredAt)
{
    public static AccountChange Of(AccountReadModel model, DateTimeOffset occurredAt) =>
        new(Guid.Parse(model.Id), model.Balance, model.Currency, model.Version, occurredAt);
}

public interface IAccountSubscription : IDisposable
{
    IAsyncEnumerable<AccountChange> ReadAllAsync(CancellationToken ct);
}

public interface IAccountChangeNotifier
{
    ValueTask PublishAsync(AccountChange change, CancellationToken ct);

    IAccountSubscription Subscribe(Guid accountId);
}

public sealed class InProcessAccountChangeNotifier : IAccountChangeNotifier
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Dictionary<Guid, Channel<AccountChange>>> _watchers = [];

    public int Watchers(Guid accountId)
    {
        lock (_gate)
        {
            return _watchers.TryGetValue(accountId, out var set) ? set.Count : 0;
        }
    }

    public ValueTask PublishAsync(AccountChange change, CancellationToken ct)
    {
        Channel<AccountChange>[] targets;
        lock (_gate)
        {
            targets = _watchers.TryGetValue(change.AccountId, out var set) ? [.. set.Values] : [];
        }

        foreach (var channel in targets)
        {
            channel.Writer.TryWrite(change);
        }

        return ValueTask.CompletedTask;
    }

    public IAccountSubscription Subscribe(Guid accountId)
    {
        var channel = Channel.CreateBounded<AccountChange>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        var id = Guid.NewGuid();
        lock (_gate)
        {
            if (!_watchers.TryGetValue(accountId, out var set))
            {
                _watchers[accountId] = set = [];
            }

            set[id] = channel;
        }

        return new Subscription(this, accountId, id, channel);
    }

    private void Remove(Guid accountId, Guid id)
    {
        lock (_gate)
        {
            if (_watchers.TryGetValue(accountId, out var set) && set.Remove(id) && set.Count == 0)
            {
                _watchers.Remove(accountId);
            }
        }
    }

    private sealed class Subscription(InProcessAccountChangeNotifier owner, Guid accountId, Guid id, Channel<AccountChange> channel) : IAccountSubscription
    {
        public IAsyncEnumerable<AccountChange> ReadAllAsync(CancellationToken ct) => channel.Reader.ReadAllAsync(ct);

        public void Dispose()
        {
            channel.Writer.TryComplete();
            owner.Remove(accountId, id);
        }
    }
}
