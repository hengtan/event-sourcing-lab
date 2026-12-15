using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lab.Transfers.Host;

/// <summary>
/// The waiting room kept in Redis, so every Transfers replica reads and changes one line. Each tenant has a sorted set of its waiting tickets
/// scored by the weighted fair finish time, and a global sorted set with the same members gives the position. Every operation is one Lua script,
/// which Redis runs alone, so a join, a claim or a release on one replica never interleaves with another replica's. The clock comes from the
/// caller (the TimeProvider), not from Redis, so the in-memory room and this one expire tickets by the same rules.
/// All keys share one hash tag, so the scripts also run on a Redis Cluster.
/// </summary>
public sealed class RedisWaitingRoom : IWaitingRoom
{
    public const string DefaultPrefix = "lab:transfers:waiting-room";

    private const string Prelude = """
        local P = KEYS[1]
        local now = tonumber(ARGV[1])
        local idle = tonumber(ARGV[2])
        local window = tonumber(ARGV[3])
        local maxwait = tonumber(ARGV[4])
        local Q = P .. ':q'
        local TEN = P .. ':tenants'
        local ALIVE = P .. ':alive'
        local REL = P .. ':rel'
        local ADM = P .. ':adm'
        local RECENT = P .. ':recent'
        local SEQ = P .. ':seq'
        local VCLOCK = P .. ':vclock'
        local LAST = P .. ':last'
        local function fmt(n) return string.format('%.0f', n) end
        local function tq(t) return P .. ':q:' .. t end
        local function trel(t) return P .. ':rel:' .. t end
        local function tk(id) return P .. ':t:' .. id end
        local function bykey(tenant, customer, transfer)
          return P .. ':k:' .. transfer .. ':' .. string.len(tenant) .. ':' .. tenant .. ':' .. customer
        end

        local function drop(id)
          local h = redis.call('HMGET', tk(id), 'tenant', 'transfer', 'member', 'customer')
          local tenant, transfer, member, customer = h[1], h[2], h[3], h[4]
          if tenant then
            if member then
              redis.call('ZREM', Q, member)
              redis.call('ZREM', tq(tenant), member)
              if redis.call('ZCARD', tq(tenant)) == 0 then redis.call('SREM', TEN, tenant) end
            end
            redis.call('ZREM', trel(tenant), id)
            if transfer and customer and redis.call('GET', bykey(tenant, customer, transfer)) == id then
              redis.call('DEL', bykey(tenant, customer, transfer))
            end
          end
          redis.call('ZREM', ALIVE, id)
          redis.call('ZREM', REL, id)
          redis.call('ZREM', ADM, id)
          redis.call('DEL', tk(id))
        end

        local function sweep()
          for _, set in ipairs({ALIVE, REL, ADM}) do
            local dead = redis.call('ZRANGEBYSCORE', set, '-inf', '(' .. fmt(now), 'LIMIT', 0, 1000)
            for _, id in ipairs(dead) do drop(id) end
          end
          redis.call('ZREMRANGEBYSCORE', RECENT, '-inf', '(' .. fmt(now - 60000))
        end

        local function live(id)
          local h = redis.call('HMGET', tk(id), 'state', 'seen', 'expires', 'before', 'member')
          if not h[1] then return nil end
          local seen, expires = tonumber(h[2]), tonumber(h[3])
          local dead
          if h[1] == 'waiting' then
            dead = now - seen > idle or now > expires - window or not h[5] or not redis.call('ZSCORE', Q, h[5])
          elseif h[1] == 'released' then
            dead = now > tonumber(h[4])
          else
            dead = now > expires
          end
          if dead then
            drop(id)
            return nil
          end
          return h[1]
        end

        local function touch(id, state)
          redis.call('HSET', tk(id), 'seen', fmt(now))
          if state == 'waiting' then
            local expires = tonumber(redis.call('HGET', tk(id), 'expires'))
            redis.call('ZADD', ALIVE, fmt(math.min(now + idle, expires - window)), id)
          end
        end

        local function view(id)
          local h = redis.call('HMGET', tk(id), 'state', 'member', 'expires', 'before')
          local position = 0
          if h[1] == 'waiting' then position = redis.call('ZRANK', Q, h[2]) + 1 end
          local observed, oldest = 0, -1
          local recent = redis.call('ZRANGE', RECENT, 0, -1, 'WITHSCORES')
          for i = 1, #recent, 2 do
            local count = tonumber(string.match(recent[i], '^%d+:(%d+):'))
            observed = observed + count
            if oldest < 0 then oldest = tonumber(recent[i + 1]) end
          end
          return { id, h[1], position, redis.call('ZCARD', Q), h[3], h[4] or '-1', observed, fmt(oldest) }
        end

        local function owned(id, tenant, customer)
          local h = redis.call('HMGET', tk(id), 'tenant', 'customer')
          return h[1] == tenant and h[2] == customer
        end

        """;

    private const string JoinScript = Prelude + """
        local tenant, customer, transfer = ARGV[5], ARGV[6], ARGV[7]
        local cost, maxqueued, id = tonumber(ARGV[8]), tonumber(ARGV[9]), ARGV[10]
        sweep()
        local held = redis.call('GET', bykey(tenant, customer, transfer))
        if held then
          local state = live(held)
          if state and owned(held, tenant, customer) then
            touch(held, state)
            return view(held)
          end
        end
        if redis.call('ZCARD', Q) >= maxqueued then return false end
        local vclock = tonumber(redis.call('GET', VCLOCK) or '0')
        local last = tonumber(redis.call('HGET', LAST, tenant) or '0')
        local finish = math.max(vclock, last) + cost
        redis.call('HSET', LAST, tenant, fmt(finish))
        local seq = redis.call('INCR', SEQ)
        local member = string.format('%016d', seq) .. ':' .. id
        local expires = now + maxwait
        redis.call('HSET', tk(id), 'tenant', tenant, 'customer', customer, 'transfer', transfer, 'state', 'waiting',
          'member', member, 'finish', fmt(finish), 'expires', fmt(expires), 'seen', fmt(now))
        redis.call('ZADD', Q, fmt(finish), member)
        redis.call('ZADD', tq(tenant), fmt(finish), member)
        redis.call('SADD', TEN, tenant)
        redis.call('ZADD', ALIVE, fmt(math.min(now + idle, expires - window)), id)
        redis.call('SET', bykey(tenant, customer, transfer), id)
        return view(id)
        """;

    private const string FindScript = Prelude + """
        local id, tenant, customer = ARGV[5], ARGV[6], ARGV[7]
        sweep()
        local state = live(id)
        if not state or not owned(id, tenant, customer) then return false end
        touch(id, state)
        return view(id)
        """;

    private const string HeldScript = Prelude + """
        local transfer, tenant, customer = ARGV[5], ARGV[6], ARGV[7]
        sweep()
        local id = redis.call('GET', bykey(tenant, customer, transfer))
        if not id or not live(id) or not owned(id, tenant, customer) then return false end
        return id
        """;

    private const string ClaimScript = Prelude + """
        local id, tenant, customer, transfer = ARGV[5], ARGV[6], ARGV[7], ARGV[8]
        sweep()
        local state = live(id)
        if not state then return { 'gone' } end
        local h = redis.call('HMGET', tk(id), 'tenant', 'customer', 'transfer')
        if h[1] ~= tenant or h[2] ~= customer or h[3] ~= transfer then return { 'mismatch' } end
        touch(id, state)
        if state == 'waiting' then return { 'waiting', view(id) } end
        if state == 'released' then
          redis.call('HSET', tk(id), 'state', 'admitted')
          redis.call('HDEL', tk(id), 'before')
          redis.call('ZREM', REL, id)
          redis.call('ZREM', trel(tenant), id)
          redis.call('ZADD', ADM, redis.call('HGET', tk(id), 'expires'), id)
        end
        return { 'admit', view(id) }
        """;

    private const string ReservedScript = Prelude + """
        sweep()
        return { redis.call('ZCARD', REL), redis.call('ZCARD', trel(ARGV[5])) }
        """;

    private const string TenantsScript = Prelude + """
        sweep()
        return redis.call('SMEMBERS', TEN)
        """;

    private const string WaitingScript = Prelude + """
        sweep()
        return redis.call('ZCARD', Q)
        """;

    private const string ReleaseScript = Prelude + """
        sweep()
        local budget = math.min(tonumber(ARGV[5]), tonumber(ARGV[6]) - redis.call('ZCARD', REL))
        if budget <= 0 then return {} end
        local free = {}
        for i = 7, #ARGV, 2 do
          free[ARGV[i]] = tonumber(ARGV[i + 1]) - redis.call('ZCARD', trel(ARGV[i]))
        end
        local front = redis.call('ZRANGE', Q, 0, 99, 'WITHSCORES')
        for i = 1, #front, 2 do
          local h = redis.call('HMGET', tk(string.sub(front[i], 18)), 'tenant', 'state')
          if h[2] == 'waiting' then
            redis.call('ZADD', tq(h[1]), 'NX', front[i + 1], front[i])
            redis.call('SADD', TEN, h[1])
          else
            redis.call('ZREM', Q, front[i])
          end
        end
        local function head(t)
          while true do
            local r = redis.call('ZRANGE', tq(t), 0, 0, 'WITHSCORES')
            if #r == 0 then
              redis.call('SREM', TEN, t)
              return nil
            end
            local id = string.sub(r[1], 18)
            if live(id) == 'waiting' then return { tonumber(r[2]), r[1], id } end
            redis.call('ZREM', tq(t), r[1])
            redis.call('ZREM', Q, r[1])
          end
        end
        local candidates = {}
        for _, t in ipairs(redis.call('SMEMBERS', TEN)) do
          if (free[t] or 0) > 0 then candidates[t] = head(t) end
        end
        local vclock = tonumber(redis.call('GET', VCLOCK) or '0')
        local released = {}
        local before = now + window
        while #released < budget do
          local best = nil
          for t, h in pairs(candidates) do
            if best == nil then
              best = t
            else
              local b = candidates[best]
              if h[1] < b[1] or (h[1] == b[1] and h[2] < b[2]) then best = t end
            end
          end
          if best == nil then break end
          local h = candidates[best]
          redis.call('ZREM', Q, h[2])
          redis.call('ZREM', tq(best), h[2])
          redis.call('ZREM', ALIVE, h[3])
          redis.call('HSET', tk(h[3]), 'state', 'released', 'before', fmt(before))
          redis.call('HDEL', tk(h[3]), 'member')
          redis.call('ZADD', REL, fmt(before), h[3])
          redis.call('ZADD', trel(best), fmt(before), h[3])
          if h[1] > vclock then vclock = h[1] end
          released[#released + 1] = h[3]
          free[best] = free[best] - 1
          if free[best] > 0 then candidates[best] = head(best) else candidates[best] = nil end
          if redis.call('ZCARD', tq(best)) == 0 then redis.call('SREM', TEN, best) end
        end
        redis.call('SET', VCLOCK, fmt(vclock))
        if #released > 0 then
          redis.call('ZADD', RECENT, fmt(now), fmt(redis.call('INCR', SEQ)) .. ':' .. #released .. ':')
        end
        return released
        """;

    private static readonly TimeSpan BreakFor = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(1);

    private readonly Lazy<Task<IConnectionMultiplexer>> _redis;
    private readonly RedisKey _base;
    private readonly WaitingRoomSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<RedisWaitingRoom> _logger;
    private long _brokenUntilMs;

    public RedisWaitingRoom(Func<Task<IConnectionMultiplexer>> connect, string prefix, WaitingRoomSettings settings, TimeProvider time, ILogger<RedisWaitingRoom> logger)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix.Contains('{') || prefix.Contains('}'))
        {
            throw new InvalidOperationException("Transfers:WaitingRoom:RedisPrefix must be a non-empty string without braces.");
        }

        _redis = new Lazy<Task<IConnectionMultiplexer>>(connect);
        _base = "{" + prefix + "}";
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>Transfers:WaitingRoom:Redis when set, otherwise null and the room stays in the process.</summary>
    public static string? ConnectionFrom(IConfiguration configuration) =>
        configuration["Transfers:WaitingRoom:Redis"] is { Length: > 0 } connection ? connection : null;

    public static string PrefixFrom(IConfiguration configuration) =>
        configuration["Transfers:WaitingRoom:RedisPrefix"] is { Length: > 0 } prefix ? prefix : DefaultPrefix;

    public static Func<Task<IConnectionMultiplexer>> Connector(string connection) => async () =>
    {
        var options = ConfigurationOptions.Parse(connection);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1000;
        options.SyncTimeout = 500;
        options.AsyncTimeout = 500;
        return await ConnectionMultiplexer.ConnectAsync(options);
    };

    public async Task<int> WaitingAsync(CancellationToken ct) => (int)(long)(await EvalAsync(WaitingScript, [], ct)).Result;

    public async Task<TicketView?> JoinAsync(string tenant, string customer, Guid transferId, long weight, CancellationToken ct)
    {
        var cost = Math.Max(1, WaitingRoom.CostScale / Math.Max(1, weight));
        var (result, now) = await EvalAsync(
            JoinScript, [tenant, customer, transferId.ToString("N"), cost, _settings.MaxQueued, Guid.NewGuid().ToString("N")], ct);
        return result.IsNull ? null : View((RedisResult[])result!, now);
    }

    public async Task<TicketView?> FindAsync(Guid ticketId, string tenant, string customer, CancellationToken ct)
    {
        var (result, now) = await EvalAsync(FindScript, [ticketId.ToString("N"), tenant, customer], ct);
        return result.IsNull ? null : View((RedisResult[])result!, now);
    }

    public async Task<Guid?> HeldForAsync(string tenant, string customer, Guid transferId, CancellationToken ct)
    {
        var (result, _) = await EvalAsync(HeldScript, [transferId.ToString("N"), tenant, customer], ct);
        return result.IsNull ? null : Guid.ParseExact((string)result!, "N");
    }

    public async Task<Claim> TryClaimAsync(Guid ticketId, string tenant, string customer, Guid transferId, CancellationToken ct)
    {
        var (result, now) = await EvalAsync(ClaimScript, [ticketId.ToString("N"), tenant, customer, transferId.ToString("N")], ct);
        var parts = (RedisResult[])result!;
        return (string)parts[0]! switch
        {
            "gone" => new Claim(ClaimOutcome.Gone, null),
            "mismatch" => new Claim(ClaimOutcome.Mismatch, null),
            "waiting" => new Claim(ClaimOutcome.StillWaiting, View((RedisResult[])parts[1]!, now)),
            _ => new Claim(ClaimOutcome.Admit, View((RedisResult[])parts[1]!, now)),
        };
    }

    public async Task<(int Global, int Tenant)> ReservedAsync(string tenant, CancellationToken ct)
    {
        var parts = (RedisResult[])(await EvalAsync(ReservedScript, [tenant], ct)).Result!;
        return ((int)(long)parts[0], (int)(long)parts[1]);
    }

    public async Task<IReadOnlyList<string>> WaitingTenantsAsync(CancellationToken ct) =>
        [.. ((RedisResult[])(await EvalAsync(TenantsScript, [], ct)).Result!).Select(r => (string)r!).Order(StringComparer.Ordinal)];

    public async Task<IReadOnlyList<Guid>> ReleaseAsync(int batch, int globalFree, IReadOnlyDictionary<string, int> tenantFree, CancellationToken ct)
    {
        var args = new List<RedisValue> { batch, globalFree };
        foreach (var (tenant, free) in tenantFree)
        {
            args.Add(tenant);
            args.Add(free);
        }

        var (result, _) = await EvalAsync(ReleaseScript, [.. args], ct);
        return [.. ((RedisResult[])result!).Select(r => Guid.ParseExact((string)r!, "N"))];
    }

    private TicketView View(RedisResult[] r, DateTimeOffset now)
    {
        var state = (string)r[1]! switch
        {
            "waiting" => TicketState.Waiting,
            "released" => TicketState.Released,
            _ => TicketState.Admitted,
        };
        var position = (int)(long)r[2];
        var expires = DateTimeOffset.FromUnixTimeMilliseconds(Millis(r[4]));
        var before = Millis(r[5]) is var b and >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(b) : (DateTimeOffset?)null;
        var oldest = Millis(r[7]) is var o and >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(o) : (DateTimeOffset?)null;
        var wait = state == TicketState.Waiting ? WaitEstimate.For(position, (int)(long)r[6], oldest, now, _settings) : TimeSpan.Zero;
        return new TicketView(Guid.ParseExact((string)r[0]!, "N"), state, position, (int)(long)r[3], wait, expires, state == TicketState.Released ? before : null);
    }

    private static long Millis(RedisResult value) => long.Parse((string)value!, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private async Task<(RedisResult Result, DateTimeOffset Now)> EvalAsync(string script, RedisValue[] args, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        if (Environment.TickCount64 < Interlocked.Read(ref _brokenUntilMs))
        {
            throw new WaitingRoomUnavailableException("The shared waiting room is unavailable.");
        }

        RedisValue[] all =
        [
            nowMs, (long)_settings.IdleTimeout.TotalMilliseconds, (long)_settings.SubmitWindow.TotalMilliseconds, (long)_settings.MaxWait.TotalMilliseconds, .. args,
        ];
        try
        {
            var redis = await _redis.Value.WaitAsync(CallTimeout, ct);
            var result = await redis.GetDatabase().ScriptEvaluateAsync(script, [_base], all).WaitAsync(CallTimeout, ct);
            return (result, now);
        }
        catch (Exception error) when (error is RedisException or TimeoutException)
        {
            Interlocked.Exchange(ref _brokenUntilMs, Environment.TickCount64 + (long)BreakFor.TotalMilliseconds);
            _logger.LogWarning("Shared waiting room unavailable ({Error}); admission falls back to the cap for {Seconds} s.", error.GetType().Name, BreakFor.TotalSeconds);
            throw new WaitingRoomUnavailableException("The shared waiting room is unavailable.", error);
        }
    }
}
