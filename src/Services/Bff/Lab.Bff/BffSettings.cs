namespace Lab.Bff;

public sealed record BffSettings(
    TimeSpan IdleTimeout,
    TimeSpan AbsoluteLifetime,
    TimeSpan RefreshLead,
    bool SecureCookies,
    IReadOnlyList<string> AllowedOrigins,
    long MaxRequestBodyBytes,
    TimeSpan UpstreamTimeout)
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DefaultAbsoluteLifetime = TimeSpan.FromHours(8);
    public static readonly TimeSpan DefaultRefreshLead = TimeSpan.FromSeconds(30);
    public const long DefaultMaxRequestBodyBytes = 1024 * 1024;
    public static readonly TimeSpan TouchEvery = TimeSpan.FromSeconds(20);

    public string CookieName => SecureCookies ? "__Host-lab_session" : "lab_session";
}
