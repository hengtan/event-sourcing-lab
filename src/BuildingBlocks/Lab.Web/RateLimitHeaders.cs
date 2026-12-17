using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Lab.Web;

/// <summary>
/// The RateLimit-Policy and RateLimit fields of the IETF draft draft-ietf-httpapi-ratelimit-headers, written from what the shared
/// store answered. Each rule is one policy: q is the permit and w the window in seconds; r is the calls left now and t the seconds
/// until the whole permit is back, rounded up.
/// </summary>
public static class RateLimitHeaders
{
    public const string PolicyHeader = "RateLimit-Policy";
    public const string StateHeader = "RateLimit";

    public static void Write(HttpResponse response, IReadOnlyList<QuotaState> quotas)
    {
        if (quotas.Count == 0 || response.HasStarted)
        {
            return;
        }

        response.Headers[PolicyHeader] = Policy(quotas);
        response.Headers[StateHeader] = State(quotas);
    }

    public static string Policy(IEnumerable<QuotaState> quotas) =>
        string.Join(", ", quotas.Select(q => string.Create(CultureInfo.InvariantCulture, $"\"{q.Scope}\";q={q.Rule.Permit};w={(long)q.Rule.Window.TotalSeconds}")));

    public static string State(IEnumerable<QuotaState> quotas) =>
        string.Join(", ", quotas.Select(q => string.Create(CultureInfo.InvariantCulture, $"\"{q.Scope}\";r={q.Remaining};t={ResetSeconds(q.Reset)}")));

    public static long ResetSeconds(TimeSpan reset) => reset <= TimeSpan.Zero ? 0 : (long)Math.Ceiling(reset.TotalSeconds);
}
