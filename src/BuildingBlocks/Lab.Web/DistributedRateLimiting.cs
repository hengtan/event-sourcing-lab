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

public sealed record DistributedRateLimitSettings(bool Enabled, string? RedisConnection, LimitStoreFailMode WhenStoreUnavailable, TimeSpan StoreTimeout, TimeSpan BreakFor)
{
    public static DistributedRateLimitSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection("RateLimit:Distributed");
        var settings = new DistributedRateLimitSettings(
            section.GetValue("Enabled", false),
            section["Redis"] is { Length: > 0 } own ? own : configuration["Redis:ConnectionString"] is { Length: > 0 } shared ? shared : null,
            ParseMode(section["WhenStoreUnavailable"] ?? "local"),
            TimeSpan.FromMilliseconds(section.GetValue("StoreTimeoutMs", 250)),
            TimeSpan.FromSeconds(section.GetValue("BreakSeconds", 5)));
        if (settings.StoreTimeout <= TimeSpan.Zero || settings.BreakFor < TimeSpan.Zero)
        {
            throw new InvalidOperationException("RateLimit:Distributed needs StoreTimeoutMs >= 1 and BreakSeconds >= 0.");
        }

        if (settings.Enabled && settings.RedisConnection is null)
        {
            throw new InvalidOperationException("RateLimit:Distributed:Enabled needs RateLimit:Distributed:Redis or Redis:ConnectionString.");
        }

        return settings;
    }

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

public readonly record struct LimitDecision(bool Allowed, TimeSpan RetryAfter);

/// <summary>
/// The generic cell rate algorithm in integer microseconds. The only state is the theoretical arrival time (TAT) of the next call.
/// Every call moves it forward by one emission interval (window / permit); a call is allowed while the TAT stays within one full
/// window of now, so a caller idle for a window may burst the whole permit at once and then holds the average rate.
/// The same arithmetic runs inside Redis as a Lua script.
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
        local next = {}
        local wait = 0
        for i = 1, count do
          local interval = tonumber(ARGV[2 * i - 1])
          local permit = tonumber(ARGV[2 * i])
          local tat = tonumber(redis.call('GET', KEYS[i]))
          if tat == nil or tat < now then
            tat = now
          end
          local candidate = tat + interval
          local allowAt = candidate - interval * permit
          if now < allowAt then
            if allowAt - now > wait then
              wait = allowAt - now
            end
          end
          next[i] = candidate
        end
        if wait > 0 then
          return { 0, string.format('%.0f', wait) }
        end
        for i = 1, count do
          local ttl = math.ceil((next[i] - now) / 1000) + 1
          redis.call('SET', KEYS[i], string.format('%.0f', next[i]), 'PX', ttl)
        end
        return { 1, '0' }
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
            var waitMicros = long.Parse((string)result[1]!, System.Globalization.CultureInfo.InvariantCulture);
            return new LimitDecision((long)result[0] == 1, TimeSpan.FromMicroseconds(waitMicros));
        }
        catch (Exception error) when (error is RedisException or TimeoutException or InvalidCastException or FormatException)
        {
            Interlocked.Exchange(ref _brokenUntilMs, now + (long)settings.BreakFor.TotalMilliseconds);
            logger.LogWarning("Rate limit store unavailable ({Error}); deciding with the route's fail mode for {Seconds} s.", error.GetType().Name, settings.BreakFor.TotalSeconds);
            return null;
        }
    }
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

    public static void UseDistributedRateLimiting(WebApplication app)
    {
        var store = app.Services.GetRequiredService<IRateLimitStore>();
        var settings = app.Services.GetRequiredService<DistributedRateLimitSettings>();
        var rules = app.Services.GetRequiredService<RateLimitSettings>();
        var local = app.Services.GetRequiredService<LocalRateLimiter>().Limiter;
        app.Use(async (context, next) =>
        {
            if (LabRateLimiting.IsExempt(context))
            {
                await next();
                return;
            }

            var decision = await store.TryAcquireAsync(LabRateLimiting.CallerKey(context), RulesFor(context, rules), context.RequestAborted);
            if (decision is { } shared)
            {
                if (!shared.Allowed)
                {
                    LabMetrics.RateLimitRejected("redis");
                    await LabRateLimiting.RateLimited(shared.RetryAfter).ExecuteAsync(context);
                    return;
                }

                await next();
                return;
            }

            var mode = ModeFor(context, settings);
            LabMetrics.RateLimitUnavailable(mode.ToString().ToLowerInvariant());
            switch (mode)
            {
                case LimitStoreFailMode.Closed:
                    await LabRateLimiting.Retryable(
                        StatusCodes.Status503ServiceUnavailable, UnavailableCode,
                        "The rate limit could not be checked and this operation does not run without it. Nothing was done, so the same request can be retried after the time in Retry-After.",
                        1).ExecuteAsync(context);
                    return;
                case LimitStoreFailMode.Local:
                    using (var lease = local.AttemptAcquire(context))
                    {
                        if (!lease.IsAcquired)
                        {
                            LabMetrics.RateLimitRejected("local");
                            await LabRateLimiting.RateLimited(lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : TimeSpan.FromSeconds(1)).ExecuteAsync(context);
                            return;
                        }
                    }

                    break;
            }

            await next();
        });
    }
}
