using System.Globalization;
using System.Threading.RateLimiting;
using Lab.Auth;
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
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = RejectAsync;
            o.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(context => Sliding(context, "all", settings.Global, _ => true)),
                PartitionedRateLimiter.Create<HttpContext, string>(context => Sliding(context, "write", settings.Write, IsWrite)));
        });
        return services;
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
        var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : 1;
        await Retryable(StatusCodes.Status429TooManyRequests, RateLimitedCode, "Too many requests. Try again after the time in the Retry-After header.", seconds)
            .ExecuteAsync(context.HttpContext);
    }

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
