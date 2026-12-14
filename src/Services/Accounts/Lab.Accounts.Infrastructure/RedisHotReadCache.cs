using System.Globalization;
using System.Text.Json;
using Lab.Accounts.Application;
using StackExchange.Redis;

namespace Lab.Accounts.Infrastructure;

public sealed class RedisHotReadCache(IConnectionMultiplexer redis, HotReadCacheOptions options) : IHotReadCache
{
    private const string KeyPrefix = "lab:accounts:balance:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly LuaScript SetIfNewer = LuaScript.Prepare(
        """
        local current = redis.call('HGET', @key, 'rev')
        if current and tonumber(current) >= tonumber(@rev) then
            return 0
        end
        redis.call('HSET', @key, 'rev', @rev, 'view', @view)
        redis.call('PEXPIRE', @key, @ttl)
        return 1
        """);

    private static string KeyOf(Guid accountId) => KeyPrefix + accountId.ToString("N");

    public async Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        var raw = await redis.GetDatabase().HashGetAsync(KeyOf(accountId), "view");
        return raw.IsNullOrEmpty ? null : JsonSerializer.Deserialize<AccountView>((string)raw!, Json);
    }

    public async Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct)
    {
        var result = await SetIfNewer.EvaluateAsync(redis.GetDatabase(), new
        {
            key = (RedisKey)KeyOf(view.AccountId),
            rev = view.Version.ToString(CultureInfo.InvariantCulture),
            view = JsonSerializer.Serialize(view, Json),
            ttl = Math.Max(1L, (long)options.NextTtl().TotalMilliseconds),
        });
        return (long)result == 1;
    }
}
