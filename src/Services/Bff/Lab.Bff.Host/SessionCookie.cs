using Lab.Bff;
using Microsoft.AspNetCore.Http;

namespace Lab.Bff.Host;

public sealed class SessionCookie(BffSettings settings)
{
    public string? Read(HttpContext context) =>
        context.Request.Cookies.TryGetValue(settings.CookieName, out var value) ? value : null;

    public void Issue(HttpContext context, string sessionId) =>
        context.Response.Cookies.Append(settings.CookieName, sessionId, Options());

    public void Clear(HttpContext context)
    {
        var options = Options();
        options.Expires = DateTimeOffset.UnixEpoch;
        options.MaxAge = TimeSpan.Zero;
        context.Response.Cookies.Append(settings.CookieName, string.Empty, options);
    }

    private CookieOptions Options() => new()
    {
        HttpOnly = true,
        Secure = settings.SecureCookies,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
    };
}
