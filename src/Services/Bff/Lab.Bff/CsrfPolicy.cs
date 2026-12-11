namespace Lab.Bff;

public enum CsrfVerdict { Allowed, MissingHeader, ForeignOrigin }

public sealed class CsrfPolicy(IEnumerable<string> allowedOrigins)
{
    public const string HeaderName = "X-Lab-Csrf";
    public const string HeaderValue = "1";
    public const string RejectedCode = "csrf.rejected";

    private static readonly string[] SafeMethods = ["GET", "HEAD", "OPTIONS", "TRACE"];

    private readonly HashSet<string> _allowed = new(allowedOrigins.Select(Normalize), StringComparer.Ordinal);

    public static bool IsSafe(string method) =>
        SafeMethods.Contains(method, StringComparer.OrdinalIgnoreCase);

    public CsrfVerdict Check(string method, string? csrfHeader, string? origin, string? referer)
    {
        if (IsSafe(method))
        {
            return CsrfVerdict.Allowed;
        }

        if (!string.Equals(csrfHeader, HeaderValue, StringComparison.Ordinal))
        {
            return CsrfVerdict.MissingHeader;
        }

        var claimed = !string.IsNullOrEmpty(origin) ? origin : OriginOfReferer(referer);
        return claimed is not null && _allowed.Contains(Normalize(claimed)) ? CsrfVerdict.Allowed : CsrfVerdict.ForeignOrigin;
    }

    private static string? OriginOfReferer(string? referer) =>
        Uri.TryCreate(referer, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.GetLeftPart(UriPartial.Authority) : null;

    private static string Normalize(string origin) => origin.Trim().TrimEnd('/').ToLowerInvariant();
}
