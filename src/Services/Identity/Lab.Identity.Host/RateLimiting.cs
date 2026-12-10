using System.Globalization;
using System.Threading.RateLimiting;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Identity.Host;

public sealed record RateLimitRule(int Permit, TimeSpan Window);

public sealed record RateLimitSettings(RateLimitRule Global, RateLimitRule Login, RateLimitRule Register)
{
    public static RateLimitSettings From(IConfiguration configuration) => new(
        Rule(configuration, "Global", 300, 60),
        Rule(configuration, "Login", 10, 60),
        Rule(configuration, "Register", 5, 60));

    private static RateLimitRule Rule(IConfiguration configuration, string name, int permit, int windowSeconds)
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

public static class IdentityRateLimiting
{
    public const string LoginPolicy = "identity-login";
    public const string RegisterPolicy = "identity-register";

    public static IServiceCollection AddIdentityRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = RateLimitSettings.From(configuration);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = RejectAsync;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.Request.Path.StartsWithSegments("/health", StringComparison.Ordinal)
                    ? RateLimitPartition.GetNoLimiter("health")
                    : RateLimitPartition.GetSlidingWindowLimiter(ClientAddress.Key(context), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = settings.Global.Permit,
                        Window = settings.Global.Window,
                        SegmentsPerWindow = 6,
                        QueueLimit = 0,
                    }));
            o.AddPolicy(LoginPolicy, context => Fixed(context, settings.Login));
            o.AddPolicy(RegisterPolicy, context => Fixed(context, settings.Register));
        });
        return services;
    }

    public static WebApplication UseIdentityRateLimiting(this WebApplication app)
    {
        app.UseLabForwardedHeaders();
        app.UseRateLimiter();
        return app;
    }

    private static RateLimitPartition<string> Fixed(HttpContext context, RateLimitRule rule) =>
        RateLimitPartition.GetFixedWindowLimiter(ClientAddress.Key(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rule.Permit,
            Window = rule.Window,
            QueueLimit = 0,
        });

    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken ct)
    {
        var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : 1;
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        await Results.Problem(
            title: "identity.rate_limited",
            detail: "Too many requests from this address. Try again later.",
            statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(context.HttpContext);
    }
}
