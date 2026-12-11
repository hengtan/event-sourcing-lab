using System.Globalization;
using StackExchange.Redis;

namespace Lab.Bff.Host;

public sealed class RedisSessionStore(IConnectionMultiplexer redis, SessionCodec codec) : ISessionStore
{
    public const string KeyPrefix = "lab:bff:session:";
    public const string LockPrefix = "lab:bff:lock:";

    private static readonly LuaScript Create = LuaScript.Prepare(
        """
        redis.call('HSET', @key, 'open', @open, 'sealed', @secret, 'seen', @seen, 'v', @v)
        redis.call('PEXPIRE', @key, @ttl)
        return 1
        """);

    private static readonly LuaScript Replace = LuaScript.Prepare(
        """
        if redis.call('HGET', @key, 'v') ~= @expected then
            return 0
        end
        redis.call('HSET', @key, 'open', @open, 'sealed', @secret, 'seen', @seen, 'v', @v)
        redis.call('PEXPIRE', @key, @ttl)
        return 1
        """);

    private static readonly LuaScript Touch = LuaScript.Prepare(
        """
        if redis.call('EXISTS', @key) == 0 then
            return 0
        end
        redis.call('HSET', @key, 'seen', @seen)
        redis.call('PEXPIRE', @key, @ttl)
        return 1
        """);

    private static readonly LuaScript Unlock = LuaScript.Prepare(
        """
        if redis.call('GET', @key) == @token then
            return redis.call('DEL', @key)
        end
        return 0
        """);

    private static string KeyOf(string id) => KeyPrefix + id;

    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    public Task CreateAsync(SessionRecord record, TimeSpan timeToLive, CancellationToken ct)
    {
        var stored = codec.Encode(record);
        return Guard(() => Create.EvaluateAsync(redis.GetDatabase(), new
        {
            key = (RedisKey)KeyOf(record.Id),
            open = (RedisValue)stored.Open,
            secret = (RedisValue)stored.Sealed,
            seen = Number(stored.LastSeenAt.ToUnixTimeMilliseconds()),
            v = Number(stored.Version),
            ttl = Number((long)timeToLive.TotalMilliseconds),
        }));
    }

    public async Task<SessionRecord?> GetAsync(string id, CancellationToken ct)
    {
        var fields = await Guard(() => redis.GetDatabase().HashGetAsync(KeyOf(id), ["open", "sealed", "seen", "v"]));
        if (fields.Any(f => f.IsNull))
        {
            return null;
        }

        return codec.Decode(id, new StoredSession((string)fields[0]!, (string)fields[1]!, DateTimeOffset.FromUnixTimeMilliseconds((long)fields[2]), (long)fields[3]));
    }

    public async Task<bool> ReplaceAsync(SessionRecord next, long expectedVersion, TimeSpan timeToLive, CancellationToken ct)
    {
        var stored = codec.Encode(next);
        var result = await Guard(() => Replace.EvaluateAsync(redis.GetDatabase(), new
        {
            key = (RedisKey)KeyOf(next.Id),
            expected = Number(expectedVersion),
            open = (RedisValue)stored.Open,
            secret = (RedisValue)stored.Sealed,
            seen = Number(stored.LastSeenAt.ToUnixTimeMilliseconds()),
            v = Number(stored.Version),
            ttl = Number((long)timeToLive.TotalMilliseconds),
        }));
        return (long)result == 1;
    }

    public async Task<bool> TouchAsync(string id, DateTimeOffset seenAt, TimeSpan timeToLive, CancellationToken ct)
    {
        var result = await Guard(() => Touch.EvaluateAsync(redis.GetDatabase(), new
        {
            key = (RedisKey)KeyOf(id),
            seen = Number(seenAt.ToUnixTimeMilliseconds()),
            ttl = Number((long)timeToLive.TotalMilliseconds),
        }));
        return (long)result == 1;
    }

    public async Task DeleteAsync(string id, CancellationToken ct) =>
        await Guard(() => redis.GetDatabase().KeyDeleteAsync(KeyOf(id)));

    public async Task<IAsyncDisposable?> TryLockAsync(string id, TimeSpan lease, CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("N");
        var key = LockPrefix + id;
        var taken = await Guard(() => redis.GetDatabase().StringSetAsync(key, token, lease, When.NotExists));
        return taken ? new Release(redis, key, token) : null;
    }

    private static async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            throw new SessionStoreUnavailableException("The session store (Redis) is not reachable.", ex);
        }
    }

    private static async Task Guard(Func<Task> call) =>
        await Guard(async () =>
        {
            await call();
            return true;
        });

    private sealed class Release(IConnectionMultiplexer redis, string key, string token) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await Unlock.EvaluateAsync(redis.GetDatabase(), new { key = (RedisKey)key, token = (RedisValue)token });
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
            }
        }
    }
}
