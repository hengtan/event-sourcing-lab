using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lab.Web;

public enum QuotaStoreFailMode
{
    Open,
    Closed,
    Local,
}

public sealed record TenantQuotaSettings(bool Enabled, int DefaultWriteQuota, TimeSpan Window, QuotaStoreFailMode WhenStoreUnavailable, string? RedisConnection, TimeSpan StoreTimeout, TimeSpan BreakFor)
{
    public const int MaxQuota = 1_000_000;
    public const int SafeDefaultWriteQuota = 3000;

    public static TenantQuotaSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection("TenantQuota");
        var mode = section["WhenStoreUnavailable"] ?? "open";
        var settings = new TenantQuotaSettings(
            section.GetValue("Enabled", false),
            section.GetValue("DefaultWriteQuota", SafeDefaultWriteQuota),
            TimeSpan.FromSeconds(section.GetValue("WindowSeconds", 60)),
            mode.ToLowerInvariant() switch
            {
                "open" => QuotaStoreFailMode.Open,
                "closed" => QuotaStoreFailMode.Closed,
                "local" => QuotaStoreFailMode.Local,
                _ => throw new InvalidOperationException("TenantQuota:WhenStoreUnavailable must be open, closed or local."),
            },
            section["Redis"] is { Length: > 0 } own ? own : configuration["Redis:ConnectionString"] is { Length: > 0 } shared ? shared : null,
            TimeSpan.FromMilliseconds(section.GetValue("StoreTimeoutMs", 250)),
            TimeSpan.FromSeconds(section.GetValue("BreakSeconds", 5)));
        if (settings.Window < TimeSpan.FromSeconds(1) || settings.Window > TimeSpan.FromHours(1))
        {
            throw new InvalidOperationException("TenantQuota:WindowSeconds must be between 1 and 3600.");
        }

        if (settings.DefaultWriteQuota is < 1 or > MaxQuota)
        {
            throw new InvalidOperationException($"TenantQuota:DefaultWriteQuota must be between 1 and {MaxQuota}.");
        }

        if (settings.StoreTimeout <= TimeSpan.Zero || settings.BreakFor < TimeSpan.Zero)
        {
            throw new InvalidOperationException("TenantQuota needs StoreTimeoutMs >= 1 and BreakSeconds >= 0.");
        }

        return settings;
    }

    public static void Validate(TenantCatalog catalog)
    {
        foreach (var id in catalog.Ids)
        {
            if (catalog.Find(id)!.WriteQuota is < 1 or > MaxQuota)
            {
                throw new InvalidOperationException($"Tenant {id} needs a WriteQuota between 1 and {MaxQuota}.");
            }
        }
    }
}

public readonly record struct QuotaRule(int Permit, TimeSpan Window);

/// <summary>Level is in permit-milliseconds: a full bucket holds Permit x WindowMs, one write costs WindowMs and every millisecond refills Permit. All integers, so the Redis script and this code agree to the unit.</summary>
public readonly record struct BucketState(long Level, long StampMs);

public readonly record struct QuotaDecision(bool Allowed, int Remaining, TimeSpan RetryAfter);

/// <summary>A token bucket that refills the whole quota once per window. The same arithmetic runs inside Redis as a Lua script.</summary>
public static class TokenBucket
{
    public static (BucketState Next, QuotaDecision Decision) Take(BucketState? state, long nowMs, QuotaRule rule)
    {
        var window = (long)rule.Window.TotalMilliseconds;
        long permit = rule.Permit;
        var full = permit * window;
        var (level, stamp) = state is { } s ? (s.Level, s.StampMs) : (full, nowMs);
        if (nowMs > stamp)
        {
            level += (nowMs - stamp) * permit;
            stamp = nowMs;
        }

        level = Math.Min(level, full);
        if (level >= window)
        {
            level -= window;
            return (new BucketState(level, stamp), new QuotaDecision(true, (int)(level / window), TimeSpan.Zero));
        }

        var waitMs = (window - level + permit - 1) / permit;
        return (new BucketState(level, stamp), new QuotaDecision(false, 0, TimeSpan.FromMilliseconds(waitMs)));
    }
}

public interface ITenantQuotaStore
{
    /// <summary>Takes one write from the tenant's bucket. Null means the store could not answer in time.</summary>
    Task<QuotaDecision?> TryTakeAsync(string tenant, QuotaRule rule, CancellationToken ct);
}

/// <summary>Per process. Used when no Redis is configured, so a single instance (tests, a bare run) still has the quota.</summary>
public sealed class InMemoryTenantQuotaStore(TimeProvider time) : ITenantQuotaStore
{
    private readonly Dictionary<string, BucketState> _buckets = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public Task<QuotaDecision?> TryTakeAsync(string tenant, QuotaRule rule, CancellationToken ct)
    {
        lock (_gate)
        {
            var (next, decision) = TokenBucket.Take(_buckets.TryGetValue(tenant, out var state) ? state : null, time.GetUtcNow().ToUnixTimeMilliseconds(), rule);
            _buckets[tenant] = next;
            return Task.FromResult<QuotaDecision?>(decision);
        }
    }
}

/// <summary>
/// One bucket per tenant in Redis, shared by every replica. The script reads, refills and takes in one step, with the Redis clock,
/// so replicas with drifting clocks still draw from the same budget. A failure or a slow answer opens a short breaker.
/// </summary>
public sealed class RedisTenantQuotaStore(Func<Task<IConnectionMultiplexer>> connect, TenantQuotaSettings settings, TimeProvider time, ILogger<RedisTenantQuotaStore> logger) : ITenantQuotaStore
{
    public const string KeyPrefix = "lab:quota:write:";

    private const string Script = """
        local clock = redis.call('TIME')
        local now = tonumber(clock[1]) * 1000 + math.floor(tonumber(clock[2]) / 1000)
        local permit = tonumber(ARGV[1])
        local window = tonumber(ARGV[2])
        local full = permit * window
        local stored = redis.call('HMGET', KEYS[1], 'level', 'stamp')
        local level = tonumber(stored[1])
        local stamp = tonumber(stored[2])
        if level == nil or stamp == nil then
          level = full
          stamp = now
        end
        if now > stamp then
          level = level + (now - stamp) * permit
          stamp = now
        end
        if level > full then
          level = full
        end
        local allowed = 0
        local wait = 0
        if level >= window then
          level = level - window
          allowed = 1
        else
          wait = math.floor((window - level + permit - 1) / permit)
        end
        redis.call('HSET', KEYS[1], 'level', string.format('%.0f', level), 'stamp', string.format('%.0f', stamp))
        redis.call('PEXPIRE', KEYS[1], window)
        return { allowed, math.floor(level / window), wait }
        """;

    private readonly Lazy<Task<IConnectionMultiplexer>> _redis = new(connect);
    private long _brokenUntilMs;

    public static Func<Task<IConnectionMultiplexer>> Connector(string connection) => async () =>
    {
        var options = ConfigurationOptions.Parse(connection);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1000;
        options.SyncTimeout = 500;
        options.AsyncTimeout = 500;
        return await ConnectionMultiplexer.ConnectAsync(options);
    };

    public async Task<QuotaDecision?> TryTakeAsync(string tenant, QuotaRule rule, CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        if (now < Interlocked.Read(ref _brokenUntilMs))
        {
            return null;
        }

        try
        {
            var redis = await _redis.Value.WaitAsync(settings.StoreTimeout, ct);
            var result = (RedisResult[])(await redis.GetDatabase()
                .ScriptEvaluateAsync(Script, [(RedisKey)(KeyPrefix + tenant)], [rule.Permit, (long)rule.Window.TotalMilliseconds])
                .WaitAsync(settings.StoreTimeout, ct))!;
            return new QuotaDecision((long)result[0] == 1, (int)(long)result[1], TimeSpan.FromMilliseconds((long)result[2]));
        }
        catch (Exception error) when (error is RedisException or TimeoutException or InvalidCastException)
        {
            Interlocked.Exchange(ref _brokenUntilMs, now + (long)settings.BreakFor.TotalMilliseconds);
            logger.LogWarning("Tenant quota store unavailable ({Error}); deciding without it for {Seconds} s.", error.GetType().Name, settings.BreakFor.TotalSeconds);
            return null;
        }
    }
}

public enum QuotaOutcome
{
    Allowed,
    Exceeded,
    StoreUnavailable,
}

public sealed record TenantQuotaResult(QuotaOutcome Outcome, string Tenant, QuotaRule Rule, TimeSpan RetryAfter, bool DecidedLocally = false);

/// <summary>
/// Resolves the tenant's write quota from the catalog (the service default when the tenant sets none) and takes one write from its bucket.
/// With a fallback store (the local fail mode), a shared store that cannot answer hands the decision to a per replica bucket instead.
/// </summary>
public sealed class TenantQuota(ITenantQuotaStore store, TenantCatalog catalog, TenantQuotaSettings settings, ITenantQuotaStore? fallback = null)
{
    public QuotaRule RuleFor(string tenant) =>
        new(catalog.Find(tenant)?.WriteQuota ?? settings.DefaultWriteQuota, settings.Window);

    public string MetricTag(string tenant) => catalog.Find(tenant) is { } known ? known.Id : "other";

    public async Task<TenantQuotaResult> TakeAsync(string tenant, CancellationToken ct)
    {
        var id = tenant.ToLowerInvariant();
        var rule = RuleFor(id);
        var decision = await store.TryTakeAsync(id, rule, ct);
        var local = false;
        if (decision is null && fallback is not null)
        {
            decision = await fallback.TryTakeAsync(id, rule, ct);
            local = true;
        }

        return decision switch
        {
            null => new TenantQuotaResult(QuotaOutcome.StoreUnavailable, id, rule, TimeSpan.Zero),
            { Allowed: true } => new TenantQuotaResult(QuotaOutcome.Allowed, id, rule, TimeSpan.Zero, local),
            { } refused => new TenantQuotaResult(QuotaOutcome.Exceeded, id, rule, refused.RetryAfter, local),
        };
    }
}

/// <summary>
/// The write quota of a whole tenant, on top of the per caller limit. It runs only where TenantQuota:Enabled is true, so a write
/// that crosses two services (the BFF, then Accounts) is counted once. Service tokens are exempt, as with the per caller limit,
/// so the saga calling Accounts never spends the tenant's budget a second time.
/// </summary>
public static class LabTenantQuota
{
    public const string ExceededCode = "tenant_quota_exceeded";
    public const string UnavailableCode = "tenant_quota_unavailable";
    public const string TenantField = "tenant";
    public const string QuotaField = "quota";
    public const string WindowField = "windowSeconds";

    public static IServiceCollection AddLabTenantQuota(this IServiceCollection services, IConfiguration configuration, TenantCatalog catalog)
    {
        var settings = TenantQuotaSettings.From(configuration);
        if (!settings.Enabled)
        {
            return services;
        }

        TenantQuotaSettings.Validate(catalog);
        services.AddSingleton(settings);
        if (settings.RedisConnection is { } connection)
        {
            services.AddSingleton<ITenantQuotaStore>(sp => new RedisTenantQuotaStore(
                RedisTenantQuotaStore.Connector(connection), settings, TimeProvider.System, sp.GetRequiredService<ILogger<RedisTenantQuotaStore>>()));
        }
        else
        {
            services.AddSingleton<ITenantQuotaStore>(_ => new InMemoryTenantQuotaStore(TimeProvider.System));
        }

        var fallback = settings.WhenStoreUnavailable == QuotaStoreFailMode.Local && settings.RedisConnection is not null
            ? new InMemoryTenantQuotaStore(TimeProvider.System)
            : null;
        services.AddSingleton(sp => new TenantQuota(sp.GetRequiredService<ITenantQuotaStore>(), sp.GetRequiredService<TenantCatalog>(), settings, fallback));
        return services;
    }

    public static string? TenantOf(HttpContext context, IConfiguration configuration) =>
        context.User.Identity?.IsAuthenticated == true
            ? context.User.Tenant() ?? TenantCatalog.DefaultTenant
            : configuration.IsEnabled() ? null : TenantCatalog.DefaultTenant;

    public static WebApplication UseLabTenantQuota(WebApplication app)
    {
        var quota = app.Services.GetService<TenantQuota>();
        if (quota is null)
        {
            return app;
        }

        var settings = app.Services.GetRequiredService<TenantQuotaSettings>();
        app.Use(async (context, next) =>
        {
            if (!LabRateLimiting.IsWrite(context) || LabRateLimiting.IsExempt(context) || TenantOf(context, app.Configuration) is not { } tenant)
            {
                await next();
                return;
            }

            var result = await quota.TakeAsync(tenant, context.RequestAborted);
            if (result.DecidedLocally)
            {
                LabMetrics.TenantQuotaUnavailable("local");
            }

            switch (result.Outcome)
            {
                case QuotaOutcome.Exceeded:
                    LabMetrics.TenantQuotaRejected(quota.MetricTag(result.Tenant));
                    var seconds = Math.Max(1, (int)Math.Ceiling(result.RetryAfter.TotalSeconds));
                    await LabRateLimiting.Retryable(
                        StatusCodes.Status429TooManyRequests, ExceededCode,
                        $"Tenant {result.Tenant} used its write quota of {result.Rule.Permit} per {(int)result.Rule.Window.TotalSeconds} s, shared by every caller of the tenant. Nothing was done; retry after the time in Retry-After.",
                        seconds,
                        new Dictionary<string, object?>
                        {
                            [TenantField] = result.Tenant,
                            [QuotaField] = result.Rule.Permit,
                            [WindowField] = (int)result.Rule.Window.TotalSeconds,
                        }).ExecuteAsync(context);
                    return;
                case QuotaOutcome.StoreUnavailable when settings.WhenStoreUnavailable == QuotaStoreFailMode.Closed:
                    LabMetrics.TenantQuotaUnavailable("closed");
                    await LabRateLimiting.Retryable(
                        StatusCodes.Status503ServiceUnavailable, UnavailableCode,
                        "The tenant quota could not be checked. Nothing was done, so the same Idempotency-Key can be retried after the time in Retry-After.",
                        1).ExecuteAsync(context);
                    return;
                case QuotaOutcome.StoreUnavailable:
                    LabMetrics.TenantQuotaUnavailable("open");
                    break;
            }

            await next();
        });
        return app;
    }
}
