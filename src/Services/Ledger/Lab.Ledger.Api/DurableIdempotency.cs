using System.Security.Cryptography;
using System.Text.Json;
using Lab.Auth;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;

namespace Lab.Ledger.Api;

/// <summary>
/// The Idempotency-Key of every Ledger route that moves money, kept in <see cref="ILedgerIdempotencyStore"/> instead of process memory. The
/// key is reserved before the route runs, a second request with it answers 409 idempotency.in_progress while the reservation lives, and a
/// success is stored as the exact bytes that went out, so every retry, even one that reaches a process started after the first answered,
/// gets the same status, Location and body. A failure gives the key back. See docs/LEDGER.md.
/// </summary>
public static class DurableIdempotency
{
    public static RouteHandlerBuilder WithDurableIdempotency(this RouteHandlerBuilder builder) => builder.AddEndpointFilter(InvokeAsync);

    private static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return await next(context);
        }

        var route = http.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? http.Request.Path.Value ?? string.Empty;
        var owner = new IdempotencyOwner(http.User.Tenant() ?? TenantCatalog.DefaultTenant, http.User.Subject() ?? "anonymous", route, key);
        var store = http.RequestServices.GetRequiredService<ILedgerIdempotencyStore>();
        var reservation = await store.ReserveAsync(owner, RequestHash(http, context.Arguments), http.RequestAborted);

        switch (reservation.State)
        {
            case ReservationState.Completed:
                LabMetrics.IdempotencyHit(route, "replayed");
                IdempotencyScope.MarkReplayed();
                return new StoredResponseResult(reservation.Response!);
            case ReservationState.PayloadMismatch:
                LabMetrics.IdempotencyHit(route, "payload_mismatch");
                return Error.BusinessRule("idempotency.key_reuse", "This Idempotency-Key was already used with a different request.").ToProblem();
            case ReservationState.InProgress:
                LabMetrics.IdempotencyHit(route, "in_progress");
                return (Error.Conflict(
                    "idempotency.in_progress",
                    "A request with this Idempotency-Key is still being processed. Repeat it with the same key after the time in Retry-After.")
                    with { RetryAfter = reservation.RetryAfter ?? TimeSpan.FromSeconds(1) }).ToProblem();
        }

        object? result;
        using (LedgerIdempotencyContext.Enter(owner, reservation.Token))
        {
            try
            {
                result = await next(context);
            }
            catch
            {
                await store.ReleaseAsync(owner, reservation.Token, CancellationToken.None);
                throw;
            }
        }

        if (result is IResult produced && await CaptureAsync(http, produced) is { Status: >= 200 and < 300 } response)
        {
            await store.CompleteAsync(owner, reservation.Token, response, CancellationToken.None);
            return new StoredResponseResult(response);
        }

        await store.ReleaseAsync(owner, reservation.Token, CancellationToken.None);
        return result;
    }

    /// <summary>The method, the path (which carries the resource id) and the request values the route bound. The same request always hashes the same.</summary>
    private static string RequestHash(HttpContext http, IList<object?> arguments)
    {
        var values = arguments.Where(a => a is null || IsRequestValue(a.GetType())).ToList();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { method = http.Request.Method, path = http.Request.Path.Value, values });
        return Convert.ToHexString(SHA256.HashData(payload));
    }

    private static bool IsRequestValue(Type type) =>
        type.IsPrimitive || type == typeof(string) || type == typeof(Guid) || type.Namespace == typeof(Contracts.WalletResponse).Namespace;

    /// <summary>Runs the route's result against an empty response to read the bytes it would write. Nothing reaches the caller yet.</summary>
    private static async Task<StoredResponse> CaptureAsync(HttpContext http, IResult result)
    {
        var probe = new DefaultHttpContext { RequestServices = http.RequestServices };
        await using var body = new MemoryStream();
        probe.Response.Body = body;
        await result.ExecuteAsync(probe);
        var location = probe.Response.Headers.Location.ToString();
        return new StoredResponse(probe.Response.StatusCode, location.Length == 0 ? null : location, probe.Response.ContentType, body.ToArray());
    }
}

/// <summary>Writes a stored response exactly as it was first written: the same status, Location, content type and body bytes.</summary>
public sealed class StoredResponseResult(StoredResponse response) : IResult, IStatusCodeHttpResult
{
    public int? StatusCode => response.Status;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = response.Status;
        if (response.Location is not null)
        {
            httpContext.Response.Headers.Location = response.Location;
        }

        if (response.ContentType is not null)
        {
            httpContext.Response.ContentType = response.ContentType;
        }

        httpContext.Response.ContentLength = response.Body.Length;
        await httpContext.Response.Body.WriteAsync(response.Body, httpContext.RequestAborted);
    }
}
