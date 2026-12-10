using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Lab.Providers.Aggregation;

/// <summary>
/// The adapter for Plaid's sandbox. It is written from Plaid's public documentation and tested against recorded-shape responses.
/// It has not been run against the real Plaid sandbox: that needs the user's own client id and secret.
/// Plaid reports money out as positive and uses major-unit decimals, so this adapter flips the sign and converts to minor units.
/// </summary>
public sealed class PlaidAggregator(HttpClient http, string clientId, string secret, TimeSpan? notReadyDelay = null) : IAccountAggregator
{
    public const string SandboxBaseUrl = "https://sandbox.plaid.com";

    public async Task<LinkToken> CreateLinkTokenAsync(string tenantId, string userId, CancellationToken ct)
    {
        var body = await PostAsync("/link/token/create", new JsonObject
        {
            ["client_name"] = "Lab",
            ["language"] = "en",
            ["country_codes"] = new JsonArray("GB", "US"),
            ["user"] = new JsonObject { ["client_user_id"] = $"{tenantId}:{userId}" },
            ["products"] = new JsonArray("transactions"),
        }, ct);
        return new LinkToken(body["link_token"]!.GetValue<string>(), DateTimeOffset.Parse(body["expiration"]!.GetValue<string>(), CultureInfo.InvariantCulture));
    }

    /// <summary>Sandbox only: Plaid creates a public token without the browser flow, so tests and demos can link an item.</summary>
    public async Task<string> CreateSandboxPublicTokenAsync(string institutionId, CancellationToken ct) =>
        (await PostAsync("/sandbox/public_token/create", new JsonObject
        {
            ["institution_id"] = institutionId,
            ["initial_products"] = new JsonArray("transactions"),
        }, ct))["public_token"]!.GetValue<string>();

    public async Task<LinkedItem> ExchangePublicTokenAsync(string publicToken, CancellationToken ct)
    {
        var body = await PostAsync("/item/public_token/exchange", new JsonObject { ["public_token"] = publicToken }, ct);
        return new LinkedItem(body["item_id"]!.GetValue<string>(), body["access_token"]!.GetValue<string>());
    }

    public async Task<IReadOnlyList<AggregatedAccount>> GetAccountsAsync(string accessToken, CancellationToken ct)
    {
        var body = await PostAsync("/accounts/get", new JsonObject { ["access_token"] = accessToken }, ct);
        return [.. body["accounts"]!.AsArray().Select(a => new AggregatedAccount(
            a!["account_id"]!.GetValue<string>(),
            a["name"]!.GetValue<string>(),
            a["mask"]?.GetValue<string>() ?? string.Empty,
            a["type"]!.GetValue<string>(),
            a["balances"]!["iso_currency_code"]?.GetValue<string>() ?? "USD",
            Minor(a["balances"]!["current"]) ?? 0,
            Minor(a["balances"]!["available"])))];
    }

    public async Task<TransactionSync> SyncTransactionsAsync(string accessToken, string? cursor, CancellationToken ct)
    {
        var request = new JsonObject { ["access_token"] = accessToken };
        if (cursor is not null)
        {
            request["cursor"] = cursor;
        }

        var body = await PostWithRetryWhileNotReadyAsync("/transactions/sync", request, ct);
        return new TransactionSync(
            [.. body["added"]!.AsArray().Select(t => new AggregatedTransaction(
                t!["transaction_id"]!.GetValue<string>(),
                t["account_id"]!.GetValue<string>(),
                DateOnly.Parse(t["date"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                t["name"]!.GetValue<string>(),
                -(Minor(t["amount"]) ?? 0),
                t["iso_currency_code"]?.GetValue<string>() ?? "USD"))],
            [.. body["removed"]!.AsArray().Select(r => r!["transaction_id"]!.GetValue<string>())],
            body["next_cursor"]!.GetValue<string>(),
            body["has_more"]!.GetValue<bool>());
    }

    private static long? Minor(JsonNode? amount) =>
        amount is null ? null : (long)Math.Round(amount.GetValue<decimal>() * 100m, MidpointRounding.AwayFromZero);

    private async Task<JsonNode> PostWithRetryWhileNotReadyAsync(string path, JsonObject body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await PostAsync(path, body, ct);
            }
            catch (ProviderRejectedException ex) when (ex.Code == "PRODUCT_NOT_READY" && attempt < 10)
            {
                await Task.Delay(notReadyDelay ?? TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    private async Task<JsonNode> PostAsync(string path, JsonObject body, CancellationToken ct)
    {
        body["client_id"] = clientId;
        body["secret"] = secret;
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync(path, body, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderUnavailableException("Plaid could not be reached.", ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if ((int)response.StatusCode >= 500)
            {
                throw new ProviderUnavailableException($"Plaid answered {(int)response.StatusCode}.");
            }

            var json = JsonNode.Parse(text) ?? throw new ProviderUnavailableException("Plaid answered with an empty body.");
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderRejectedException(json["error_code"]?.GetValue<string>() ?? "UNKNOWN", json["error_message"]?.GetValue<string>() ?? "Plaid refused the request.");
            }

            return json;
        }
    }
}
