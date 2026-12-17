using System.Globalization;
using System.Threading.RateLimiting;
using Lab.Auth;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Web;

public sealed record RateLimitRule(int Permit, TimeSpan Window);

public sealed record RateLimitSettings(RateLimitRule Global, RateLimitRule Write)
{
    public static RateLimitSettings From(IConfiguration configuration) => new(
        Rule(configuration, "Global", 600, 60),
        Rule(configuration, "Write", 120, 60));

    public static RateLimitRule Rule(IConfiguration configuration, string name, int permit, int windowSeconds)
    {
        var section = configuration.GetSection($"RateLimit:{name}");
        var rule = new RateLimitRule(section.GetValue("Permit", permit), TimeSpan.FromSeconds(section.GetValue("WindowSeconds", windowSeconds)));
        if (rule.Permit < 1 || rule.Window < TimeSpan.FromSeconds(1))
        {
            throw new InvalidOperationException($"RateLimit:{name} needs Permit >= 1 and WindowSeconds >= 1.");
        }

        return rule;
    }
}

/// <summary>
/// One limiter for every service. A sliding window per caller covers every route; writes (the operations marked as needing an Idempotency-Key) also draw from a stricter window.
/// The caller is the signed in subject, or the client address when there is none. Service tokens, health, metrics, the contract and event streams are never throttled here (streams have their own cap).
/// </summary>
public static class LabRateLimiting
{
    public const string RateLimitedCode = "rate_limited";
    public const string RetryAfterField = "retryAfterSeconds";

    public static IServiceCollection AddLabRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = RateLimitSettings.From(configuration);
        var shared = DistributedRateLimitSettings.From(configuration);
        var distributed = shared.Enabled;
        var replicas = distributed ? shared.Replicas : 1;
        var global = distributed ? shared.Share(settings.Global) : settings.Global;
        var write = distributed ? shared.Share(settings.Write) : settings.Write;
        var local = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(context => Sliding(context, "all", global, _ => true)),
            PartitionedRateLimiter.Create<HttpContext, string>(context => Sliding(context, "write", write, IsWrite)));
        services.AddSingleton(settings);
        services.AddSingleton(new LocalRateLimiter(local));
        services.AddSingleton(new LocalAddressRateLimiter(replicas));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = RejectAsync;
            if (!distributed)
            {
                o.GlobalLimiter = local;
            }
        });
        DistributedRateLimiting.AddDistributedRateLimiting(services, configuration);
        return services;
    }

    /// <summary>
    /// Runs the address limits (Identity's login, sign up and e-mail routes) and the per caller limit: in memory by default, in Redis
    /// where RateLimit:Distributed:Enabled is true. With the shared store down, each replica falls back to 1/N of every rule.
    /// </summary>
    public static WebApplication UseLabRateLimiting(WebApplication app)
    {
        if (app.Services.GetService<IRateLimitStore>() is not null)
        {
            app.UseRateLimiter();
            DistributedRateLimiting.UseDistributedRateLimiting(app);
            return app;
        }

        AddressRateLimiting.UseLocalAddressRateLimiting(app, app.Services.GetRequiredService<LocalAddressRateLimiter>());
        app.UseRateLimiter();
        return app;
    }

    public static string CallerKey(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true && context.User.Subject() is { Length: > 0 } subject
            ? $"customer:{subject}"
            : $"ip:{ClientAddress.Key(context)}";

    private static readonly string[] SafeMethods = ["GET", "HEAD", "OPTIONS", "TRACE"];

    public static bool IsWrite(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        return metadata?.GetMetadata<IdempotencyKeyRequired>() is not null
            || (metadata?.GetMetadata<WritesOnUnsafeMethods>() is not null && !SafeMethods.Contains(context.Request.Method, StringComparer.OrdinalIgnoreCase));
    }

    public static bool IsExempt(HttpContext context)
    {
        var path = context.Request.Path;
        return path.StartsWithSegments("/health", StringComparison.Ordinal)
            || path.StartsWithSegments("/metrics", StringComparison.Ordinal)
            || path.StartsWithSegments("/openapi", StringComparison.Ordinal)
            || path.Value?.EndsWith("/stream", StringComparison.Ordinal) == true
            || context.Request.Headers.Accept.ToString().Contains(ServerSentEvents.ContentType, StringComparison.Ordinal)
            || context.User.IsService();
    }

    private static RateLimitPartition<string> Sliding(HttpContext context, string scope, RateLimitRule rule, Func<HttpContext, bool> applies) =>
        IsExempt(context) || !applies(context)
            ? RateLimitPartition.GetNoLimiter($"{scope}:none")
            : RateLimitPartition.GetSlidingWindowLimiter($"{scope}:{CallerKey(context)}", _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = rule.Permit,
                Window = rule.Window,
                SegmentsPerWindow = 6,
                QueueLimit = 0,
            });

    public static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken ct)
    {
        LabMetrics.RateLimitRejected("local");
        await RateLimited(context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : TimeSpan.FromSeconds(1))
            .ExecuteAsync(context.HttpContext);
    }

    /// <summary>The 429 for a caller over its own limit. Retry-After rounds the wait up to whole seconds, never below 1, so a client that waits it is never refused again for the same reason.</summary>
    public static IResult RateLimited(TimeSpan wait) =>
        Retryable(StatusCodes.Status429TooManyRequests, RateLimitedCode, "Too many requests. Try again after the time in the Retry-After header.", RetryAfterSeconds(wait));

    public static int RetryAfterSeconds(TimeSpan wait) => Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));

    public static IResult Retryable(int statusCode, string title, string detail, int seconds, IReadOnlyDictionary<string, object?>? extensions = null) =>
        new RetryableResult(statusCode, title, detail, seconds, extensions);

    private sealed class RetryableResult(int statusCode, string title, string detail, int seconds, IReadOnlyDictionary<string, object?>? extensions) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            var fields = new Dictionary<string, object?> { [RetryAfterField] = seconds };
            foreach (var (key, value) in extensions ?? new Dictionary<string, object?>())
            {
                fields[key] = value;
            }

            return Results.Problem(title: title, detail: detail, statusCode: statusCode, extensions: fields).ExecuteAsync(httpContext);
        }
    }
}
