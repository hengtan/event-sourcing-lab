using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Lab.Bff;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Lab.Bff.Host;

public sealed class BffProxy(
    SessionService sessions,
    SessionCookie cookie,
    UpstreamMap upstreams,
    IHttpClientFactory clients,
    BffSettings settings,
    ILogger<BffProxy> logger)
{
    private static readonly string[] Methods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE"];

    public async Task<IResult> HandleAsync(HttpContext http, string service, string? path)
    {
        var method = http.Request.Method;
        var decision = ProxyRules.Decide(method, service, path);
        switch (decision.Verdict)
        {
            case RouteVerdict.UnknownService or RouteVerdict.Blocked:
                return Error.NotFound(BffProblems.UnknownRouteCode, "There is no such route behind this BFF.").ToProblem();
            case RouteVerdict.BadPath:
                return Error.Validation(BffProblems.InvalidPathCode, "The path is not acceptable.").ToProblem();
        }

        if (!Methods.Contains(method, StringComparer.OrdinalIgnoreCase))
        {
            return Error.BusinessRule(BffProblems.MethodNotAllowedCode, "This method is not proxied.").ToProblem(StatusCodes.Status405MethodNotAllowed);
        }

        SessionRecord? session = null;
        if (decision.NeedsSession)
        {
            var resolved = await sessions.ResolveAsync(cookie.Read(http), http.RequestAborted);
            if (resolved.IsFailure)
            {
                return Unauthenticated(http, resolved.Error);
            }

            var fresh = await sessions.EnsureFreshAsync(resolved.Value, null, Address(http), http.RequestAborted);
            if (fresh.IsFailure)
            {
                return Unauthenticated(http, fresh.Error);
            }

            session = fresh.Value;
        }

        var body = await ReadBodyAsync(http);
        if (body is null)
        {
            return Error.Validation(BffProblems.BodyTooLargeCode, $"The body may not exceed {settings.MaxRequestBodyBytes} bytes.").ToProblem(StatusCodes.Status413PayloadTooLarge);
        }

        var target = upstreams.Resolve(decision.Service, decision.Path, http.Request.QueryString.Value ?? "");
        var started = Stopwatch.GetTimestamp();
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(http, target, body, session?.AccessToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && session is not null && !http.Request.Headers.ContainsKey("X-Admin-Key"))
            {
                var rejected = session.AccessToken;
                var renewed = await sessions.EnsureFreshAsync(session, rejected, Address(http), http.RequestAborted);
                if (renewed.IsFailure)
                {
                    response.Dispose();
                    return Unauthenticated(http, renewed.Error);
                }

                if (renewed.Value.AccessToken != rejected)
                {
                    response.Dispose();
                    session = renewed.Value;
                    response = await SendAsync(http, target, body, session.AccessToken);
                }
            }
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            LabMetrics.BffUpstreamFailed(decision.Service, "timeout");
            return LabRateLimiting.Retryable(StatusCodes.Status504GatewayTimeout, BffProblems.UpstreamTimeoutCode, "The service did not answer in time.", 1);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Upstream {Service} is unreachable.", decision.Service);
            LabMetrics.BffUpstreamFailed(decision.Service, "unreachable");
            return LabRateLimiting.Retryable(StatusCodes.Status502BadGateway, BffProblems.UpstreamUnreachableCode, "The service could not be reached.", 1);
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }

        using (response)
        {
            LabMetrics.BffUpstream(decision.Service, (int)response.StatusCode, started);
            if (session is not null && IsPrivilegeChange(decision, method, response.StatusCode))
            {
                var rotated = await sessions.RotateIdAsync(session, http.RequestAborted);
                cookie.Issue(http, rotated.Id);
            }

            await RelayAsync(http, response, decision.Service);
        }

        return Results.Empty;
    }

    private static bool IsPrivilegeChange(RouteDecision decision, string method, HttpStatusCode status) =>
        decision.Service == "identity" && method.Equals("POST", StringComparison.OrdinalIgnoreCase) && decision.Path == "/me/totp/confirm" && (int)status is >= 200 and < 300;

    private IResult Unauthenticated(HttpContext http, Error error)
    {
        if (error.Code == SessionService.ExpiredCode)
        {
            cookie.Clear(http);
        }

        return BffProblems.Of(error);
    }

    private static string? Address(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null;

    private async Task<byte[]?> ReadBodyAsync(HttpContext http)
    {
        var request = http.Request;
        if (request.ContentLength == 0 || (request.ContentLength is null && !request.Headers.ContainsKey("Transfer-Encoding")))
        {
            return [];
        }

        if (request.ContentLength > settings.MaxRequestBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, http.RequestAborted);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > settings.MaxRequestBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpContext http, Uri target, byte[] body, string? accessToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), target);
        if (body.Length > 0)
        {
            var content = new ByteArrayContent(body);
            if (http.Request.ContentType is { } type)
            {
                content.Headers.TryAddWithoutValidation("Content-Type", type);
            }

            request.Content = content;
        }

        foreach (var header in http.Request.Headers)
        {
            if (ProxyRules.IsForwardedRequestHeader(header.Key) && !header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        if (Address(http) is { } address)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", address);
        }

        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        headersDeadline.CancelAfter(settings.UpstreamTimeout);
        return await clients.CreateClient(HttpIdentityGateway.ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersDeadline.Token);
    }

    private static async Task RelayAsync(HttpContext http, HttpResponseMessage response, string service)
    {
        http.RelayAsIs();
        http.Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            if (ProxyRules.IsReturnedResponseHeader(header.Key))
            {
                http.Response.Headers[header.Key] = header.Value.ToArray();
            }
        }

        if (response.Headers.Location is { IsAbsoluteUri: false } location && location.OriginalString.StartsWith('/'))
        {
            http.Response.Headers.Location = $"/api/{service}{location.OriginalString}";
        }

        var streaming = response.Content.Headers.ContentType?.MediaType == ServerSentEvents.ContentType;
        if (response.Content.Headers.ContentLength is { } length && !streaming)
        {
            http.Response.ContentLength = length;
        }

        if (streaming)
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        }

        if (http.Request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var source = await response.Content.ReadAsStreamAsync(http.RequestAborted);
        try
        {
            if (!streaming)
            {
                await source.CopyToAsync(http.Response.Body, http.RequestAborted);
                return;
            }

            await http.Response.Body.FlushAsync(http.RequestAborted);
            var chunk = new byte[8 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(chunk, http.RequestAborted);
                if (read == 0)
                {
                    return;
                }

                await http.Response.Body.WriteAsync(chunk.AsMemory(0, read), http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
            }
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
    }
}
