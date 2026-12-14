using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace Lab.Providers.Payments;

/// <summary>
/// The adapter for Stripe's API, meant for test mode (an sk_test_ key). It is written from Stripe's public documentation and tested against
/// recorded-shape responses. It has not been run against Stripe: that needs the user's own test key.
/// The reference travels as the Idempotency-Key, which is how Stripe makes a retried POST safe.
/// An intent status this adapter does not know, a body that does not parse, a missing id or amount, or an intent for another amount is
/// <see cref="ProviderOutcomeUnknownException"/>: it is never read as succeeded and never as failed.
/// </summary>
public sealed class StripePaymentProcessor(HttpClient http, string secretKey) : IPaymentProcessor
{
    public const string BaseUrl = "https://api.stripe.com";

    public async Task<Payment> ChargeAsync(PaymentRequest request, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["amount"] = request.AmountMinor.ToString(CultureInfo.InvariantCulture),
            ["currency"] = request.Currency.ToLowerInvariant(),
            ["payment_method"] = request.PaymentMethod,
            ["confirm"] = "true",
            ["automatic_payment_methods[enabled]"] = "true",
            ["automatic_payment_methods[allow_redirects]"] = "never",
            ["metadata[reference]"] = request.Reference,
        };
        if (request.Description is not null)
        {
            form["description"] = request.Description;
        }

        var (status, body) = await PostAsync("/v1/payment_intents", form, request.Reference, ct);
        if (status == HttpStatusCode.PaymentRequired && body["error"]?["payment_intent"] is JsonObject declined)
        {
            return Map(declined, request, Text(body["error"]?["code"]) ?? "card_declined", PaymentStatus.Failed);
        }

        Ensure(status, body);
        return Map(body, request, Text(body["last_payment_error"]?["code"]), null);
    }

    public async Task<Refund> RefundAsync(string paymentId, string reference, long? amountMinor, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["payment_intent"] = paymentId };
        if (amountMinor is not null)
        {
            form["amount"] = amountMinor.Value.ToString(CultureInfo.InvariantCulture);
        }

        var (status, body) = await PostAsync("/v1/refunds", form, reference, ct);
        Ensure(status, body);
        var amount = Amount(body["amount"]);
        if (Text(body["id"]) is not { Length: > 0 } id || amount is null || Text(body["status"]) is not { Length: > 0 } refundStatus)
        {
            throw Unknown("unreadable_body", "Stripe answered a refund without an id, an amount or a status.");
        }

        if (amountMinor is not null && amount != amountMinor)
        {
            throw Unknown("mismatched_body", $"Stripe answered a refund for {amount}, not the {amountMinor} we asked for.");
        }

        return new Refund(id, paymentId, reference, amount.Value, refundStatus);
    }

    private static Payment Map(JsonNode intent, PaymentRequest request, string? failureCode, PaymentStatus? forced)
    {
        var state = Text(intent["status"]);
        var status = forced ?? state switch
        {
            "succeeded" => PaymentStatus.Succeeded,
            "requires_action" => PaymentStatus.RequiresAction,
            "processing" => PaymentStatus.Processing,
            "requires_payment_method" or "canceled" => PaymentStatus.Failed,
            _ => throw Unknown("unknown_status", $"Stripe answered a payment intent in a status this adapter does not know ('{state}')."),
        };
        var amount = Amount(intent["amount"]);
        var currency = Text(intent["currency"]);
        if (Text(intent["id"]) is not { Length: > 0 } id || amount is null || currency is null)
        {
            throw Unknown("unreadable_body", "Stripe answered a payment intent without an id, an amount or a currency.");
        }

        if (amount != request.AmountMinor || !string.Equals(currency, request.Currency, StringComparison.OrdinalIgnoreCase))
        {
            throw Unknown("mismatched_body", $"Stripe answered intent {id} for {amount} {currency}, which is not the charge we sent.");
        }

        return new Payment(id, request.Reference, status, amount.Value, currency.ToUpperInvariant(), status == PaymentStatus.Succeeded ? null : failureCode);
    }

    private static ProviderOutcomeUnknownException Unknown(string reason, string message, Exception? inner = null) => new("stripe", reason, message, inner);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Amount(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var amount) ? amount : null;

    private static void Ensure(HttpStatusCode status, JsonNode body)
    {
        if ((int)status is >= 200 and < 300)
        {
            return;
        }

        if ((int)status is < 400)
        {
            throw Unknown("unexpected_http", $"Stripe answered {(int)status}, which is neither a success nor a refusal.");
        }

        var error = body["error"];
        var code = Text(error?["type"]) == "idempotency_error" ? "idempotency_error" : Text(error?["code"]) ?? "unknown";
        throw new ProviderRejectedException(code, Text(error?["message"]) ?? "Stripe refused the request.");
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> PostAsync(string path, Dictionary<string, string> form, string idempotencyKey, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secretKey);
        message.Headers.Add("Idempotency-Key", idempotencyKey);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderUnavailableException("Stripe could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ProviderUnavailableException("Stripe did not answer in time. The charge may have gone through: retry with the same reference.", ex);
        }

        using (response)
        {
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
            {
                throw new ProviderUnavailableException($"Stripe answered {(int)response.StatusCode}.");
            }

            try
            {
                return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) is JsonObject body
                    ? (response.StatusCode, body)
                    : throw Unknown("unreadable_body", "Stripe answered with a body that is not a JSON object.");
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw Unknown("unreadable_body", "Stripe answered with a body that is not JSON.", ex);
            }
        }
    }
}
