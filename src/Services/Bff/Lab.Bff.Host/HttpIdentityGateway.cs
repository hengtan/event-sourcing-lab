using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lab.Bff;

namespace Lab.Bff.Host;

public sealed class HttpIdentityGateway(IHttpClientFactory clients, UpstreamMap upstreams, TimeSpan timeout) : IIdentityGateway
{
    public const string ClientName = "bff-upstream";
    public const int MaxRefusalBytes = 8 * 1024;

    private const int Unavailable503 = 503;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Wire(string AccessToken, int ExpiresInSeconds, Guid CustomerId, string TenantId, string RefreshToken, int RefreshExpiresInSeconds);

    public async Task<LoginOutcome> LoginAsync(string email, string password, string? totpCode, string? clientAddress, CancellationToken ct)
    {
        using var request = Build(HttpMethod.Post, "/sessions", clientAddress, JsonContent.Create(new { email, password, totpCode }, options: Json));
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(timeout);
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed.Token);
            if (response.StatusCode == HttpStatusCode.OK && await ReadAsync(response, timed.Token) is { } tokens)
            {
                return LoginOutcome.Granted(tokens);
            }

            if (response.StatusCode == HttpStatusCode.OK || (int)response.StatusCode >= 500)
            {
                return LoginOutcome.Refused(new IdentityRefusal(Unavailable503, null, 1));
            }

            return LoginOutcome.Refused(new IdentityRefusal((int)response.StatusCode, await ReadBodyAsync(response, timed.Token), RetryAfter(response)));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return LoginOutcome.Refused(new IdentityRefusal(Unavailable503, null, 1));
        }
    }

    public async Task<RefreshOutcome> RefreshAsync(string refreshToken, string? clientAddress, CancellationToken ct)
    {
        using var request = Build(HttpMethod.Post, "/sessions/refresh", clientAddress, JsonContent.Create(new { refreshToken }, options: Json));
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(timeout);
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return RefreshOutcome.Rejected;
            }

            return response.StatusCode == HttpStatusCode.OK && await ReadAsync(response, timed.Token) is { } tokens
                ? RefreshOutcome.Renewed(tokens)
                : RefreshOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return RefreshOutcome.Unavailable;
        }
    }

    public async Task<bool> RevokeAsync(string accessToken, string refreshToken, CancellationToken ct)
    {
        using var request = Build(HttpMethod.Delete, "/sessions/current", null, JsonContent.Create(new { refreshToken }, options: Json));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(timeout);
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private HttpRequestMessage Build(HttpMethod method, string path, string? clientAddress, HttpContent content)
    {
        var request = new HttpRequestMessage(method, upstreams.Resolve("identity", path, "")) { Content = content };
        if (clientAddress is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", clientAddress);
        }

        return request;
    }

    private static async Task<IdentityTokens?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var wire = await response.Content.ReadFromJsonAsync<Wire>(Json, ct);
            return wire is { AccessToken.Length: > 0, RefreshToken.Length: > 0 } && wire.ExpiresInSeconds > 0 && wire.RefreshExpiresInSeconds > 0
                ? new IdentityTokens(wire.AccessToken, wire.ExpiresInSeconds, wire.CustomerId, wire.TenantId, wire.RefreshToken, wire.RefreshExpiresInSeconds)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxRefusalBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return read == 0 ? null : Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delta ? Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds)) : null;
}
