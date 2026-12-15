using System.Threading.RateLimiting;
using Lab.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Identity.Host;

public sealed record IdentityRateLimitSettings(RateLimitRule Login, RateLimitRule Register, RateLimitRule Refresh, RateLimitRule Confirm, RateLimitRule Resend, RateLimitRule PasswordResetRequest, RateLimitRule PasswordReset)
{
    public static IdentityRateLimitSettings From(IConfiguration configuration) => new(
        RateLimitSettings.Rule(configuration, "Login", 10, 60),
        RateLimitSettings.Rule(configuration, "Register", 5, 60),
        RateLimitSettings.Rule(configuration, "Refresh", 30, 60),
        RateLimitSettings.Rule(configuration, "Confirm", 10, 60),
        RateLimitSettings.Rule(configuration, "Resend", 3, 60),
        RateLimitSettings.Rule(configuration, "PasswordResetRequest", 3, 60),
        RateLimitSettings.Rule(configuration, "PasswordReset", 10, 60));
}

public static class IdentityRateLimiting
{
    public const string LoginPolicy = "identity-login";
    public const string RegisterPolicy = "identity-register";
    public const string RefreshPolicy = "identity-refresh";
    public const string ConfirmPolicy = "identity-confirm";
    public const string ResendPolicy = "identity-resend";
    public const string PasswordResetRequestPolicy = "identity-password-reset-request";
    public const string PasswordResetPolicy = "identity-password-reset";

    public static IServiceCollection AddIdentityRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = IdentityRateLimitSettings.From(configuration);
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(LoginPolicy, context => Fixed(context, settings.Login));
            o.AddPolicy(RegisterPolicy, context => Fixed(context, settings.Register));
            o.AddPolicy(RefreshPolicy, context => Fixed(context, settings.Refresh));
            o.AddPolicy(ConfirmPolicy, context => Fixed(context, settings.Confirm));
            o.AddPolicy(ResendPolicy, context => Fixed(context, settings.Resend));
            o.AddPolicy(PasswordResetRequestPolicy, context => Fixed(context, settings.PasswordResetRequest));
            o.AddPolicy(PasswordResetPolicy, context => Fixed(context, settings.PasswordReset));
        });
        return services;
    }

    private static RateLimitPartition<string> Fixed(HttpContext context, RateLimitRule rule) =>
        RateLimitPartition.GetFixedWindowLimiter(ClientAddress.Key(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rule.Permit,
            Window = rule.Window,
            QueueLimit = 0,
        });
}
