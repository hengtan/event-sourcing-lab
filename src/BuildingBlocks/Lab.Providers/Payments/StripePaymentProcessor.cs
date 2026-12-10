using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace Lab.Providers.Payments;

/// <summary>
/// The adapter for Stripe's API, meant for test mode (an sk_test_ key). It is written from Stripe's public documentation and tested against
/// recorded-shape responses. It has not been run against Stripe: that needs the user's own test key.
/// The reference travels as the Idempotency-Key, which is how Stripe makes a retried POST safe.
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
        if (status == HttpStatusCode.PaymentRequired && body["error"]?["payment_intent"] is { } declined)
        {
            return Map(declined, request, body["error"]?["code"]?.GetValue<string>() ?? "card_declined", PaymentStatus.Failed);
        }

        Ensure(status, body);
        return Map(body, request, body["last_payment_error"]?["code"]?.GetValue<string>(), null);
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
        return new Refund(body["id"]!.GetValue<string>(), paymentId, reference, body["amount"]!.GetValue<long>(), body["status"]!.GetValue<string>());
    }

    private static Payment Map(JsonNode intent, PaymentRequest request, string? failureCode, PaymentStatus? forced)
    {
        var status = forced ?? intent["status"]?.GetValue<string>() switch
        {
            "succeeded" => PaymentStatus.Succeeded,
            "requires_action" => PaymentStatus.RequiresAction,
            _ => PaymentStatus.Failed,
        };
        return new Payment(
            intent["id"]!.GetValue<string>(), request.Reference, status, intent["amount"]?.GetValue<long>() ?? request.AmountMinor,
            (intent["currency"]?.GetValue<string>() ?? request.Currency).ToUpperInvariant(), status == PaymentStatus.Succeeded ? null : failureCode);
    }

    private static void Ensure(HttpStatusCode status, JsonNode body)
    {
        if ((int)status < 400)
        {
            return;
        }

        var error = body["error"];
        var code = error?["type"]?.GetValue<string>() == "idempotency_error" ? "idempotency_error" : error?["code"]?.GetValue<string>() ?? "unknown";
        throw new ProviderRejectedException(code, error?["message"]?.GetValue<string>() ?? "Stripe refused the request.");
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

        using (response)
        {
            if ((int)response.StatusCode >= 500)
            {
                throw new ProviderUnavailableException($"Stripe answered {(int)response.StatusCode}.");
            }

            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? throw new ProviderUnavailableException("Stripe answered with an empty body.");
            return (response.StatusCode, body);
        }
    }
}
