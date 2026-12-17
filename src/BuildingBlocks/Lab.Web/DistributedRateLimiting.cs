using System.Threading.RateLimiting;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lab.Web;

/// <summary>What a route does when the shared limit store cannot answer.</summary>
public enum LimitStoreFailMode
{
    Local,
    Open,
    Closed,
}

/// <summary>Endpoint metadata that overrides RateLimit:Distributed:WhenStoreUnavailable for one route.</summary>
public sealed record LimitStoreFailModeMetadata(LimitStoreFailMode Mode);

/// <summary>
/// Replicas is how many instances of the service share the limit. While the store is down each one holds the caller to 1/N of
/// every rule, so N replicas deciding alone still add up to the limit instead of N times it.
/// </summary>
public sealed record DistributedRateLimitSettings(bool Enabled, string? RedisConnection, LimitStoreFailMode WhenStoreUnavailable, TimeSpan StoreTimeout, TimeSpan BreakFor, int Replicas = 1)
{
    public const int MaxReplicas = 1000;

    public static DistributedRateLimitSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection("RateLimit:Distributed");
        var settings = new DistributedRateLimitSettings(
            section.GetValue("Enabled", false),
            section["Redis"] is { Length: > 0 } own ? own : configuration["Redis:ConnectionString"] is { Length: > 0 } shared ? shared : null,
            ParseMode(section["WhenStoreUnavailable"] ?? "local"),
            TimeSpan.FromMilliseconds(section.GetValue("StoreTimeoutMs", 250)),
            TimeSpan.FromSeconds(section.GetValue("BreakSeconds", 5)),
            section.GetValue("Replicas", 1));
        if (settings.StoreTimeout <= TimeSpan.Zero || settings.BreakFor < TimeSpan.Zero)
        {
            throw new InvalidOperationException("RateLimit:Distributed needs StoreTimeoutMs >= 1 and BreakSeconds >= 0.");
        }

        if (settings.Replicas is < 1 or > MaxReplicas)
        {
            throw new InvalidOperationException($"RateLimit:Distributed:Replicas must be between 1 and {MaxReplicas}.");
        }

        if (settings.Enabled && settings.RedisConnection is null)
        {
            throw new InvalidOperationException("RateLimit:Distributed:Enabled needs RateLimit:Distributed:Redis or Redis:ConnectionString.");
        }

        return settings;
    }

    /// <summary>The permit one replica may hand out alone: the limit divided by the replicas, rounded down and never below 1.</summary>
    public int Share(int permit) => Math.Max(1, permit / Replicas);

    public RateLimitRule Share(RateLimitRule rule) => rule with { Permit = Share(rule.Permit) };

    public static LimitStoreFailMode ParseMode(string value) => value.ToLowerInvariant() switch
    {
        "local" => LimitStoreFailMode.Local,
        "open" => LimitStoreFailMode.Open,
        "closed" => LimitStoreFailMode.Closed,
        _ => throw new InvalidOperationException("RateLimit:Distributed:WhenStoreUnavailable must be local, open or closed."),
    };
}

/// <summary>One limit that applies to a call: the scope names the key, the rule sets the rate.</summary>
public readonly record struct ScopedRule(string Scope, RateLimitRule Rule);

/// <summary>Where one rule stands for the caller after a call: the calls left right now and the time until the whole permit is back.</summary>
public readonly record struct QuotaState(string Scope, RateLimitRule Rule, long Remaining, TimeSpan Reset);

/// <summary>The shared store's answer. Quotas is empty when the store says nothing about them, as a test double may.</summary>
public readonly record struct LimitDecision(bool Allowed, TimeSpan RetryAfter, IReadOnlyList<QuotaState>? Quotas = null);

/// <summary>
/// The generic cell rate algorithm in integer microseconds. The only state is the theoretical arrival time (TAT) of the next call.
/// Every call moves it forward by one emission interval (window / permit); a call is allowed while the TAT stays within one full
/// window of now, so a caller idle for a window may burst the whole permit at once and then holds the average rate.
/// The same arithmetic runs inside Redis as a Lua script; Take and Quota are its reference model in C#, which the unit tests check.
/// </summary>
public static class Gcra
{
    public static long IntervalMicros(RateLimitRule rule) => Math.Max(1, (long)rule.Window.TotalMicroseconds / rule.Permit);

    public static (long Tat, LimitDecision Decision) Take(long? storedTat, long nowMicros, RateLimitRule rule)
    {
        var interval = IntervalMicros(rule);
        var tolerance = interval * rule.Permit;
        var tat = Math.Max(storedTat ?? nowMicros, nowMicros);
        var next = tat + interval;
        var allowAt = next - tolerance;
        if (nowMicros < allowAt)
        {
            return (storedTat ?? nowMicros, new LimitDecision(false, TimeSpan.FromMicroseconds(allowAt - nowMicros)));
        }

        return (next, new LimitDecision(true, TimeSpan.Zero));
    }

    /// <summary>
    /// The calls a caller can still make at once and the time until the whole permit is back, read from the TAT the last call left.
    /// Like Take, it is the reference model the unit tests check, and nothing in production calls it: the Lua script computes the
    /// RateLimit numbers on its own, and only the Redis integration test covers that script.
    /// </summary>
    public static (long Remaining, long ResetMicros) Quota(long? storedTat, long nowMicros, RateLimitRule rule)
    {
        var interval = IntervalMicros(rule);
        var tat = Math.Max(storedTat ?? nowMicros, nowMicros);
        return (Math.Max(0, (nowMicros + (interval * rule.Permit) - tat) / interval), tat - nowMicros);
    }
}

public interface IRateLimitStore
{
    /// <summary>Takes one call from every rule's budget for the caller, all or nothing. Null means the store could not answer in time.</summary>
    Task<LimitDecision?> TryAcquireAsync(string caller, IReadOnlyList<ScopedRule> rules, CancellationToken ct);
}

/// <summary>
/// The per caller limit shared by every replica. One Lua script checks every rule of the call with the Redis clock and only then
/// moves the counters, so a call refused by the write rule does not spend the global one, and replicas with drifting clocks still
/// draw from one budget. A failure or a slow answer opens a short breaker, and the caller decides with the route's fail mode.
/// The keys carry the service, so replicas of one service share a budget while each service keeps its own, as with the in memory limit.
/// </summary>
public sealed class RedisRateLimitStore(Func<Task<IConnectionMultiplexer>> connect, string service, DistributedRateLimitSettings settings, TimeProvider time, ILogger<RedisRateLimitStore> logger) : IRateLimitStore
{
    public const string KeyPrefix = "lab:rl:";

    private const string Script = """
        local clock = redis.call('TIME')
        local now = tonumber(clock[1]) * 1000000 + tonumber(clock[2])
        local count = #KEYS
        local tats = {}
        local wait = 0
        for i = 1, count do
          local interval = tonumber(ARGV[2 * i - 1])
          local permit = tonumber(ARGV[2 * i])
          local tat = tonumber(redis.call('GET', KEYS[i]))
          if tat == nil or tat < now then
            tat = now
          end
          local allowAt = tat + interval - interval * permit
          if now < allowAt then
            if allowAt - now > wait then
              wait = allowAt - now
            end
          end
          tats[i] = tat
        end
        local allowed = 1
        if wait > 0 then
          allowed = 0
        end
        local reply = { allowed, string.format('%.0f', wait) }
        for i = 1, count do
          local interval = tonumber(ARGV[2 * i - 1])
          local permit = tonumber(ARGV[2 * i])
          local tat = tats[i]
          if allowed == 1 then
            tat = tat + interval
            local ttl = math.ceil((tat - now) / 1000) + 1
            redis.call('SET', KEYS[i], string.format('%.0f', tat), 'PX', ttl)
          end
          local remaining = math.floor((now + interval * permit - tat) / interval)
          if remaining < 0 then
            remaining = 0
          end
          reply[#reply + 1] = string.format('%.0f', remaining)
          reply[#reply + 1] = string.format('%.0f', tat - now)
        end
        return reply
        """;

    private readonly Lazy<Task<IConnectionMultiplexer>> _redis = new(connect);
    private long _brokenUntilMs;

    /// <summary>The caller goes inside a hash tag, so every key of one call lands on the same Redis Cluster slot and the script stays legal there.</summary>
    public static string Key(string service, string caller, string scope) => $"{KeyPrefix}{service}:{{{caller}}}:{scope}";

    public async Task<LimitDecision?> TryAcquireAsync(string caller, IReadOnlyList<ScopedRule> rules, CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        if (now < Interlocked.Read(ref _brokenUntilMs))
        {
            return null;
        }

        var keys = rules.Select(r => (RedisKey)Key(service, caller, r.Scope)).ToArray();
        var args = rules.SelectMany(r => new RedisValue[] { Gcra.IntervalMicros(r.Rule), r.Rule.Permit }).ToArray();
        try
        {
            var redis = await _redis.Value.WaitAsync(settings.StoreTimeout, ct);
            var result = (RedisResult[])(await redis.GetDatabase().ScriptEvaluateAsync(Script, keys, args).WaitAsync(settings.StoreTimeout, ct))!;
            var quotas = new QuotaState[rules.Count];
            for (var i = 0; i < rules.Count; i++)
            {
                quotas[i] = new QuotaState(rules[i].Scope, rules[i].Rule, Number(result[2 + (2 * i)]), TimeSpan.FromMicroseconds(Number(result[3 + (2 * i)])));
            }

            return new LimitDecision((long)result[0] == 1, TimeSpan.FromMicroseconds(Number(result[1])), quotas);
        }
        catch (Exception error) when (error is RedisException or TimeoutException or InvalidCastException or FormatException or IndexOutOfRangeException)
        {
            Interlocked.Exchange(ref _brokenUntilMs, now + (long)settings.BreakFor.TotalMilliseconds);
            logger.LogWarning("Rate limit store unavailable ({Error}); deciding with the route's fail mode for {Seconds} s.", error.GetType().Name, settings.BreakFor.TotalSeconds);
            return null;
        }
    }

    private static long Number(RedisResult value) => long.Parse((string)value!, System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>The per replica limiter, kept so a route can fall back to it when the shared store is down.</summary>
public sealed class LocalRateLimiter(PartitionedRateLimiter<HttpContext> limiter)
{
    public PartitionedRateLimiter<HttpContext> Limiter { get; } = limiter;
}

/// <summary>
/// Swaps the in memory limiter for the shared one where RateLimit:Distributed:Enabled is true. The rules, the caller key, the
/// exemptions and the 429 body are the same as the local limiter; only where the count lives changes.
/// </summary>
public static class DistributedRateLimiting
{
    public const string UnavailableCode = "rate_limit_unavailable";

    public static RouteHandlerBuilder WhenLimitStoreUnavailable(this RouteHandlerBuilder builder, LimitStoreFailMode mode) =>
        builder.WithMetadata(new LimitStoreFailModeMetadata(mode));

    public static IServiceCollection AddDistributedRateLimiting(IServiceCollection services, IConfiguration configuration)
    {
        var settings = DistributedRateLimitSettings.From(configuration);
        if (!settings.Enabled)
        {
            return services;
        }

        services.AddSingleton(settings);
        services.AddSingleton<IRateLimitStore>(sp => new RedisRateLimitStore(
            RedisTenantQuotaStore.Connector(settings.RedisConnection!), ServiceOf(sp.GetRequiredService<IHostEnvironment>()), settings, TimeProvider.System,
            sp.GetRequiredService<ILogger<RedisRateLimitStore>>()));
        return services;
    }

    public static string ServiceOf(IHostEnvironment environment) => environment.ApplicationName.ToLowerInvariant();

    public static IReadOnlyList<ScopedRule> RulesFor(HttpContext context, RateLimitSettings settings) =>
        LabRateLimiting.IsWrite(context)
            ? [new ScopedRule("all", settings.Global), new ScopedRule("write", settings.Write)]
            : [new ScopedRule("all", settings.Global)];

    public static LimitStoreFailMode ModeFor(HttpContext context, DistributedRateLimitSettings settings) =>
        context.GetEndpoint()?.Metadata.GetMetadata<LimitStoreFailModeMetadata>()?.Mode ?? settings.WhenStoreUnavailable;

    /// <summary>
    /// The fail mode of an address limit. It follows the route like the per caller limit, except that open becomes local: an
    /// address limit guards against password guessing and mass sign ups, so a store outage never switches it off.
    /// </summary>
    public static LimitStoreFailMode AddressModeFor(HttpContext context, DistributedRateLimitSettings settings) =>
        ModeFor(context, settings) is LimitStoreFailMode.Open ? LimitStoreFailMode.Local : ModeFor(context, settings);

    public static void UseDistributedRateLimiting(WebApplication app)
    {
        var store = app.Services.GetRequiredService<IRateLimitStore>();
        var settings = app.Services.GetRequiredService<DistributedRateLimitSettings>();
        var rules = app.Services.GetRequiredService<RateLimitSettings>();
        var local = app.Services.GetRequiredService<LocalRateLimiter>().Limiter;
        var address = app.Services.GetRequiredService<LocalAddressRateLimiter>().Limiter;
        app.Use(async (context, next) =>
        {
            var quotas = new List<QuotaState>();
            if (AddressRateLimiting.LimitOf(context) is { } limit
                && !await AdmitAsync(context, store, settings, AddressRateLimiting.CallerKey(context), [new ScopedRule(limit.Scope, limit.Rule)], AddressModeFor(context, settings), address, quotas))
            {
                return;
            }

            if (!LabRateLimiting.IsExempt(context)
                && !await AdmitAsync(context, store, settings, LabRateLimiting.CallerKey(context), RulesFor(context, rules), ModeFor(context, settings), local, quotas))
            {
                return;
            }

            await next();
        });
    }

    /// <summary>Asks the shared store for one caller's rules. True lets the call go on; false means the response was already written.</summary>
    private static async Task<bool> AdmitAsync(
        HttpContext context, IRateLimitStore store, DistributedRateLimitSettings settings, string caller, IReadOnlyList<ScopedRule> rules,
        LimitStoreFailMode mode, PartitionedRateLimiter<HttpContext> fallback, List<QuotaState> quotas)
    {
        var decision = await store.TryAcquireAsync(caller, rules, context.RequestAborted);
        if (decision is { } shared)
        {
            quotas.AddRange(shared.Quotas ?? []);
            RateLimitHeaders.Write(context.Response, quotas);
            if (shared.Allowed)
            {
                return true;
            }

            LabMetrics.RateLimitRejected("redis");
            await LabRateLimiting.RateLimited(shared.RetryAfter).ExecuteAsync(context);
            return false;
        }

        LabMetrics.RateLimitUnavailable(mode.ToString().ToLowerInvariant());
        switch (mode)
        {
            case LimitStoreFailMode.Closed:
                await LabRateLimiting.Retryable(
                    StatusCodes.Status503ServiceUnavailable, UnavailableCode,
                    "The rate limit could not be checked and this operation does not run without it. Nothing was done, so the same request can be retried after the time in Retry-After.",
                    1).ExecuteAsync(context);
                return false;
            case LimitStoreFailMode.Local:
                return await LocalAsync(context, fallback);
            default:
                return true;
        }
    }

    /// <summary>Takes one call from a per replica limiter. True lets the call go on; false means the 429 was already written.</summary>
    public static async Task<bool> LocalAsync(HttpContext context, PartitionedRateLimiter<HttpContext> limiter)
    {
        using var lease = limiter.AttemptAcquire(context);
        if (lease.IsAcquired)
        {
            return true;
        }

        LabMetrics.RateLimitRejected("local");
        await LabRateLimiting.RateLimited(lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : TimeSpan.FromSeconds(1)).ExecuteAsync(context);
        return false;
    }
}
