using Lab.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Lab.Web;

/// <summary>
/// Marks a keyed write whose repeat was checked to find a write of unknown outcome and never apply it twice. Only such an endpoint promises
/// that in its 503 store.outcome_unknown. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed record UnknownOutcomeSettledOnRepeat;

public static class StoreOutcomeUnknownEndpoints
{
    public static TBuilder SettlesUnknownOutcomeOnRepeat<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new UnknownOutcomeSettledOnRepeat());
}

/// <summary>
/// Turns a store that stopped answering into a 503 with Retry-After instead of a bare 500. A write whose outcome is unknown answers
/// store.outcome_unknown; a read the store did not answer answers store.unavailable. The idempotency layer already released the key, so
/// repeating the request with the same Idempotency-Key runs it again. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed class StoreOutcomeUnknownHandler : IExceptionHandler
{
    public const int RetryAfterSeconds = 1;

    public const string Detail =
        "The event store did not confirm the write in time, so it may or may not have been applied. Repeat the same request with the same Idempotency-Key after the time in Retry-After, and check the resource before you send a new request for the same intent.";

    public const string SettledDetail =
        "The event store did not confirm the write in time, so it may or may not have been applied. Repeat the same request with the same Idempotency-Key after the time in Retry-After: it is never applied twice, and the repeat answers with the result.";

    public const string ReadDetail =
        "The event store did not answer a read in time, so the request stopped before it finished. Try again after the time in Retry-After, with the same Idempotency-Key if the request carried one.";

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (code, detail) = exception switch
        {
            StoreOutcomeUnknownException when SettlesOnRepeat(httpContext) =>
                (StoreOutcomeUnknownException.Code, SettledDetail),
            StoreOutcomeUnknownException => (StoreOutcomeUnknownException.Code, Detail),
            StoreUnavailableException => (StoreUnavailableException.Code, ReadDetail),
            _ => (null, null),
        };
        if (code is null)
        {
            return false;
        }

        await LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, code, detail!, RetryAfterSeconds).ExecuteAsync(httpContext);
        return true;
    }

    private static bool SettlesOnRepeat(HttpContext httpContext) =>
        (httpContext.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? httpContext.GetEndpoint())?.Metadata
            .GetMetadata<UnknownOutcomeSettledOnRepeat>() is not null;
}
