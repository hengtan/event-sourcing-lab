using Lab.Bff;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Http;

namespace Lab.Bff.Host;

public static class BffProblems
{
    public const string StoreUnavailableCode = "bff.session_store_unavailable";
    public const string UpstreamUnreachableCode = "bff.upstream_unreachable";
    public const string UpstreamTimeoutCode = "bff.upstream_timeout";
    public const string UnknownRouteCode = "bff.unknown_route";
    public const string InvalidPathCode = "bff.invalid_path";
    public const string BodyTooLargeCode = "bff.body_too_large";
    public const string InvalidRequestCode = "bff.invalid_request";
    public const string MethodNotAllowedCode = "bff.method_not_allowed";

    public static IResult StoreUnavailable() =>
        LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, StoreUnavailableCode, "The session store is not reachable, so no request is let through. Retry shortly.", 2);

    public static IResult Of(Error error) =>
        error.Code == SessionService.IdentityUnavailableCode
            ? LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, error.Code, error.Message, 2)
            : error.ToProblem();

    public static IResult Refusal(IdentityRefusal refusal) =>
        refusal.Body is { Length: > 0 } body && refusal.Status is >= 400 and < 500
            ? new RelayedProblem(refusal.Status, body, refusal.RetryAfterSeconds)
            : LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, SessionService.IdentityUnavailableCode, "The identity service did not answer. Try again shortly.", refusal.RetryAfterSeconds ?? 1);

    private sealed class RelayedProblem(int status, string body, int? retryAfter) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            httpContext.Response.ContentType = "application/problem+json";
            if (retryAfter is { } seconds)
            {
                httpContext.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            await httpContext.Response.WriteAsync(body, httpContext.RequestAborted);
        }
    }
}
