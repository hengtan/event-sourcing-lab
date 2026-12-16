using Lab.Web;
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

/// <summary>
/// Identity's limits per client address. They are address limits of the shared web base, so they count in memory by default and in
/// Redis, shared by every replica, where RateLimit:Distributed:Enabled is true.
/// </summary>
public static class IdentityRateLimiting
{
    public const string LoginPolicy = "identity-login";
    public const string RegisterPolicy = "identity-register";
    public const string RefreshPolicy = "identity-refresh";
    public const string ConfirmPolicy = "identity-confirm";
    public const string ResendPolicy = "identity-resend";
    public const string PasswordResetRequestPolicy = "identity-password-reset-request";
    public const string PasswordResetPolicy = "identity-password-reset";

    public static IServiceCollection AddIdentityRateLimiting(this IServiceCollection services, IConfiguration configuration) =>
        services.AddSingleton(IdentityRateLimitSettings.From(configuration));
}
