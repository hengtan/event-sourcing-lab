using System.Text.Json;
using Lab.Accounts.Application;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lab.Accounts.Infrastructure;

public sealed class RedisAccountChangeNotifier(IConnectionMultiplexer redis, ILogger<RedisAccountChangeNotifier> logger) : IAccountChangeNotifier
{
    private const string ChannelPrefix = "lab:accounts:changes:";

    private sealed record Envelope(Guid Origin, AccountChange Change);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Guid _instance = Guid.NewGuid();
    private readonly InProcessAccountChangeNotifier _local = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (int Watchers, Action<RedisChannel, RedisValue>? Handler)> _remote = [];

    private static RedisChannel ChannelOf(Guid accountId) => RedisChannel.Literal(ChannelPrefix + accountId.ToString("N"));

    public async ValueTask PublishAsync(AccountChange change, CancellationToken ct)
    {
        await _local.PublishAsync(change, ct);
        try
        {
            var payload = JsonSerializer.Serialize(new Envelope(_instance, change), Json);
            redis.GetSubscriber().Publish(ChannelOf(change.AccountId), payload, CommandFlags.FireAndForget);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Publishing the change of an account to Redis failed; only watchers on this instance were notified.");
        }
    }

    public IAccountSubscription Subscribe(Guid accountId)
    {
        var local = _local.Subscribe(accountId);
        Retain(accountId);
        return new Tracked(local, () => Release(accountId));
    }

    private void Retain(Guid accountId)
    {
        lock (_gate)
        {
            var (watchers, handler) = _remote.GetValueOrDefault(accountId);
            if (watchers == 0)
            {
                handler = (_, message) => Deliver(message);
                try
                {
                    redis.GetSubscriber().Subscribe(ChannelOf(accountId), handler);
                }
                catch (Exception ex)
                {
                    handler = null;
                    logger.LogWarning(ex, "Subscribing to Redis failed; this watcher only sees changes made on this instance.");
                }
            }

            _remote[accountId] = (watchers + 1, handler);
        }
    }

    private void Release(Guid accountId)
    {
        lock (_gate)
        {
            if (!_remote.TryGetValue(accountId, out var state))
            {
                return;
            }

            if (state.Watchers > 1)
            {
                _remote[accountId] = (state.Watchers - 1, state.Handler);
                return;
            }

            _remote.Remove(accountId);
            if (state.Handler is not null)
            {
                try
                {
                    redis.GetSubscriber().Unsubscribe(ChannelOf(accountId), state.Handler, CommandFlags.FireAndForget);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unsubscribing from Redis failed.");
                }
            }
        }
    }

    private void Deliver(RedisValue message)
    {
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>((string)message!, Json);
        }
        catch (JsonException)
        {
            return;
        }

        if (envelope is not null && envelope.Origin != _instance)
        {
            _local.PublishAsync(envelope.Change, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed class Tracked(IAccountSubscription inner, Action release) : IAccountSubscription
    {
        public IAsyncEnumerable<AccountChange> ReadAllAsync(CancellationToken ct) => inner.ReadAllAsync(ct);

        public void Dispose()
        {
            inner.Dispose();
            release();
        }
    }
}
