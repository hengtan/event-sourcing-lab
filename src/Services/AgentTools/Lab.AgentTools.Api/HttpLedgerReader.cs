using System.Globalization;
using System.Net.Http.Headers;
using Lab.Auth;

namespace Lab.AgentTools.Api;

public sealed class GetOnlyHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        request.Method == HttpMethod.Get
            ? base.SendAsync(request, cancellationToken)
            : throw new InvalidOperationException($"The agent tools may only read. {request.Method} {request.RequestUri?.AbsolutePath} was refused before it left the process.");
}

public sealed class HttpLedgerReader(HttpClient http, TokenIssuer issuer) : ILedgerReader
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(1);

    public Task<string> WalletAsync(string tenant, Guid customerId, string currency, CancellationToken ct) =>
        GetAsync(tenant, $"/wallets/{customerId}/{currency}", ct);

    public Task<string> StatementAsync(string tenant, Guid customerId, string currency, CancellationToken ct) =>
        GetAsync(tenant, $"/wallets/{customerId}/{currency}/statement", ct);

    public Task<string> TrialBalanceAsync(string tenant, CancellationToken ct) => GetAsync(tenant, "/ledger/trial-balance", ct);

    public Task<string> OpsSummaryAsync(string tenant, CancellationToken ct) => GetAsync(tenant, "/ops/summary", ct);

    public Task<string> DivergenceEvidenceAsync(string tenant, DivergenceRequest request, CancellationToken ct)
    {
        var query = new List<string>
        {
            $"maxEvents={request.MaxEvents.ToString(CultureInfo.InvariantCulture)}",
            $"windowHours={request.WindowHours.ToString(CultureInfo.InvariantCulture)}",
        };
        if (request.ItemId is { } item)
        {
            query.Add($"itemId={item}");
        }

        if (request.Currency is { } currency)
        {
            query.Add($"currency={Uri.EscapeDataString(currency)}");
        }

        if (request.Reference is { } reference)
        {
            query.Add($"reference={Uri.EscapeDataString(reference)}");
        }

        if (request.AsOf is { } asOf)
        {
            query.Add($"asOf={Uri.EscapeDataString(asOf.ToString("O", CultureInfo.InvariantCulture))}");
        }

        if (request.Revision is { } revision)
        {
            query.Add($"revision={revision.ToString(CultureInfo.InvariantCulture)}");
        }

        return GetAsync(tenant, $"/ops/divergence-evidence?{string.Join('&', query)}", ct);
    }

    private async Task<string> GetAsync(string tenant, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue("agent-tools", LabRoles.Operator, TokenLifetime, tenant).Value);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new LedgerReadException((int)response.StatusCode);
        }

        return await response.Content.ReadAsStringAsync(ct);
    }
}
