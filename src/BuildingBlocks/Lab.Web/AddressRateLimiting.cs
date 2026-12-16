using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Lab.Web;

/// <summary>Endpoint metadata for a limit counted per client address, such as login or sign up, on top of the per caller limit.</summary>
public sealed record AddressRateLimit(string Scope, RateLimitRule Rule);

/// <summary>The per replica limiter for address limits: the whole rule without the shared store, 1/N of it while the store is down.</summary>
public sealed class LocalAddressRateLimiter
{
    public LocalAddressRateLimiter(int replicas)
    {
        Limiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            AddressRateLimiting.LimitOf(context) is { } limit
                ? RateLimitPartition.GetFixedWindowLimiter($"{limit.Scope}:{ClientAddress.Key(context)}", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, limit.Rule.Permit / replicas),
                    Window = limit.Rule.Window,
                    QueueLimit = 0,
                })
                : RateLimitPartition.GetNoLimiter("address:none"));
    }

    public PartitionedRateLimiter<HttpContext> Limiter { get; }
}

/// <summary>
/// Limits counted per client address, whoever the caller says it is. They run before the per caller limit, apply even to callers
/// that limit exempts, and live wherever that limit lives: in memory by default, in the shared store where RateLimit:Distributed:Enabled is true.
/// </summary>
public static class AddressRateLimiting
{
    public static RouteHandlerBuilder RequireAddressRateLimit(this RouteHandlerBuilder builder, string scope, RateLimitRule rule) =>
        builder.WithMetadata(new AddressRateLimit(scope, rule));

    public static AddressRateLimit? LimitOf(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<AddressRateLimit>();

    public static string CallerKey(HttpContext context) => $"ip:{ClientAddress.Key(context)}";

    public static void UseLocalAddressRateLimiting(WebApplication app, LocalAddressRateLimiter limiter) =>
        app.Use(async (context, next) =>
        {
            if (LimitOf(context) is not null && !await DistributedRateLimiting.LocalAsync(context, limiter.Limiter))
            {
                return;
            }

            await next();
        });
}
