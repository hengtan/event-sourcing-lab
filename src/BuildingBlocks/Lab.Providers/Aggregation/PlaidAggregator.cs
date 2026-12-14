using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Lab.Providers.Aggregation;

/// <summary>
/// The adapter for Plaid's sandbox. It is written from Plaid's public documentation and tested against recorded-shape responses.
/// It has not been run against the real Plaid sandbox: that needs the user's own client id and secret.
/// Plaid reports money out as positive and uses major-unit decimals, so this adapter flips the sign and converts to minor units.
/// A body that does not parse, a missing field or an amount that does not fit is <see cref="ProviderOutcomeUnknownException"/>:
/// a balance Plaid did not send is never read as zero.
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
        return Read(() => new LinkToken(Str(body, "link_token"), DateTimeOffset.Parse(Str(body, "expiration"), CultureInfo.InvariantCulture)));
    }

    /// <summary>Sandbox only: Plaid creates a public token without the browser flow, so tests and demos can link an item.</summary>
    public async Task<string> CreateSandboxPublicTokenAsync(string institutionId, CancellationToken ct)
    {
        var body = await PostAsync("/sandbox/public_token/create", new JsonObject
        {
            ["institution_id"] = institutionId,
            ["initial_products"] = new JsonArray("transactions"),
        }, ct);
        return Read(() => Str(body, "public_token"));
    }

    public async Task<LinkedItem> ExchangePublicTokenAsync(string publicToken, CancellationToken ct)
    {
        var body = await PostAsync("/item/public_token/exchange", new JsonObject { ["public_token"] = publicToken }, ct);
        return Read(() => new LinkedItem(Str(body, "item_id"), Str(body, "access_token")));
    }

    public async Task<IReadOnlyList<AggregatedAccount>> GetAccountsAsync(string accessToken, CancellationToken ct)
    {
        var body = await PostAsync("/accounts/get", new JsonObject { ["access_token"] = accessToken }, ct);
        return Read<IReadOnlyList<AggregatedAccount>>(() => [.. Required(body, "accounts").AsArray().Select(a => new AggregatedAccount(
            Str(a, "account_id"),
            Str(a, "name"),
            a!["mask"]?.GetValue<string>() ?? string.Empty,
            Str(a, "type"),
            Required(a, "balances")["iso_currency_code"]?.GetValue<string>() ?? "USD",
            Minor(Required(a, "balances")["current"]) ?? throw Unknown("unreadable_body", "Plaid answered an account without a current balance."),
            Minor(Required(a, "balances")["available"])))]);
    }

    public async Task<TransactionSync> SyncTransactionsAsync(string accessToken, string? cursor, CancellationToken ct)
    {
        var request = new JsonObject { ["access_token"] = accessToken };
        if (cursor is not null)
        {
            request["cursor"] = cursor;
        }

        var body = await PostWithRetryWhileNotReadyAsync("/transactions/sync", request, ct);
        return Read(() => new TransactionSync(
            [.. Required(body, "added").AsArray().Select(t => new AggregatedTransaction(
                Str(t, "transaction_id"),
                Str(t, "account_id"),
                DateOnly.Parse(Str(t, "date"), CultureInfo.InvariantCulture),
                Str(t, "name"),
                -(Minor(Required(t, "amount")) ?? 0),
                t!["iso_currency_code"]?.GetValue<string>() ?? "USD"))],
            [.. Required(body, "removed").AsArray().Select(r => Str(r, "transaction_id"))],
            Str(body, "next_cursor"),
            Required(body, "has_more").GetValue<bool>()));
    }

    private static long? Minor(JsonNode? amount) =>
        amount is null ? null : checked((long)Math.Round(amount.GetValue<decimal>() * 100m, MidpointRounding.AwayFromZero));

    private static ProviderOutcomeUnknownException Unknown(string reason, string message, Exception? inner = null) => new("plaid", reason, message, inner);

    private static JsonNode Required(JsonNode? parent, string name) =>
        parent?[name] ?? throw Unknown("unreadable_body", $"Plaid answered without '{name}'.");

    private static string Str(JsonNode? parent, string name) => Required(parent, name).GetValue<string>();

    /// <summary>Every read of a Plaid body goes through here, so a field of the wrong type or an amount that does not fit never escapes as a crash or a default.</summary>
    private static T Read<T>(Func<T> map)
    {
        try
        {
            return map();
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
        {
            throw Unknown("unreadable_body", "Plaid answered a field that could not be read.", ex);
        }
    }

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
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ProviderUnavailableException("Plaid did not answer in time.", ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if ((int)response.StatusCode >= 500)
            {
                throw new ProviderUnavailableException($"Plaid answered {(int)response.StatusCode}.");
            }

            JsonNode json;
            try
            {
                json = JsonNode.Parse(text) as JsonObject ?? throw Unknown("unreadable_body", "Plaid answered with a body that is not a JSON object.");
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw Unknown("unreadable_body", "Plaid answered with a body that is not JSON.", ex);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderRejectedException(json["error_code"]?.GetValue<string>() ?? "UNKNOWN", json["error_message"]?.GetValue<string>() ?? "Plaid refused the request.");
            }

            return json;
        }
    }
}
