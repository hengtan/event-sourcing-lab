namespace Lab.Bff;

public enum RouteVerdict { Allowed, UnknownService, BadPath, Blocked }

public sealed record RouteDecision(RouteVerdict Verdict, string Service, string Path, bool NeedsSession);

public static class ProxyRules
{
    public static readonly IReadOnlyList<string> Services = ["identity", "accounts", "transfers", "ledger", "orders", "inventory", "payments", "invoices", "notifications", "antifraud"];

    public static readonly IReadOnlyList<string> ForwardedRequestHeaders =
    [
        "Accept", "Accept-Language", "Content-Type", "Idempotency-Key", "Queue-Token", "X-Correlation-Id", "X-Admin-Key", "Last-Event-ID",
        "traceparent", "tracestate", "baggage", "If-Match", "If-None-Match", "User-Agent",
    ];

    public static readonly IReadOnlyList<string> ReturnedResponseHeaders =
    [
        "Content-Type", "Retry-After", "X-Correlation-Id", "Idempotency-Replayed", "Location", "ETag", "Cache-Control", "X-Accel-Buffering",
    ];

    public static bool IsForwardedRequestHeader(string name) => ForwardedRequestHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static bool IsReturnedResponseHeader(string name) => ReturnedResponseHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static RouteDecision Decide(string method, string service, string? path)
    {
        var name = service.ToLowerInvariant();
        if (!Services.Contains(name, StringComparer.Ordinal))
        {
            return new RouteDecision(RouteVerdict.UnknownService, name, "", true);
        }

        var clean = "/" + (path ?? "").TrimStart('/');
        if (!IsCleanPath(clean))
        {
            return new RouteDecision(RouteVerdict.BadPath, name, clean, true);
        }

        if (name == "identity" && (clean == "/sessions" || clean.StartsWith("/sessions/", StringComparison.Ordinal)))
        {
            return new RouteDecision(RouteVerdict.Blocked, name, clean, true);
        }

        var open = name == "identity" && ((method.Equals("POST", StringComparison.OrdinalIgnoreCase) && clean is "/customers" or "/customers/confirm" or "/customers/confirmation")
            || (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && clean == "/banks"));
        return new RouteDecision(RouteVerdict.Allowed, name, clean, !open);
    }

    private static bool IsCleanPath(string path)
    {
        if (path.Length > 2048 || path.Contains('\\') || path.Contains("//", StringComparison.Ordinal) || path.Contains('%'))
        {
            return false;
        }

        return path.Split('/').All(s => s is not ("." or "..") && s.All(c => c > 0x20 && c != 0x7f));
    }
}
