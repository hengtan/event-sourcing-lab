using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Banking;
using Lab.Resilience;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// A second bank protocol, the kind a new partner bank brings: payments instead of transfers, a bearer key, money as an object with the
/// amount in minor units, its own state names and its own error body. Everything is translated at this edge, so nothing behind the port changes.
/// </summary>
public sealed class PaymentsV2BankingProvider(HttpClient http, ResiliencePipeline pipeline) : IBankingProvider
{
    public const string Adapter = "payments-v2";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Authorize(HttpClient client, string apiKey) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

    public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) =>
        BankHttp.GuardAsync(pipeline, token => PaymentAsync(() => http.PostAsJsonAsync("/v2/payments", new PaymentOrder(
            request.Reference, request.TenantId, new Money(request.AmountMinor, request.Currency), new Creditor(request.Destination)), Json, token), token), ct);

    public async Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await BankHttp.GuardAsync(pipeline, token => PaymentAsync(() => http.GetAsync($"/v2/payments/{Uri.EscapeDataString(reference)}", token), token), ct);
        }
        catch (BankRejectedException rejected) when (rejected.Code == "bank.not_found")
        {
            return null;
        }
    }

    public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) =>
        BankHttp.GuardAsync(pipeline, async token =>
        {
            using var response = await BankHttp.SendAsync(() => http.GetAsync("/v2/statement", token), token);
            if (!response.IsSuccessStatusCode)
            {
                throw await RefusalAsync(response, token);
            }

            var statement = await BankHttp.ReadAsync<Statement>(response, Json, token);
            if (statement.Entries is null || statement.Entries.Any(e => e is null || e.Amount is null || string.IsNullOrEmpty(e.ClientReference)))
            {
                throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnreadableBody, "The bank answered a statement without readable entries.");
            }

            return (IReadOnlyList<BankStatementLine>)[.. statement.Entries.Select(e =>
                new BankStatementLine(e!.ClientReference, e.PaymentId, e.Amount!.Minor, e.Amount.Currency, e.BookedAt))];
        }, ct);

    private static async Task<BankTransfer> PaymentAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        using var response = await BankHttp.SendAsync(send, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await RefusalAsync(response, ct);
        }

        var payment = await BankHttp.ReadAsync<Payment>(response, Json, ct);
        if (payment.Amount is null || string.IsNullOrEmpty(payment.State))
        {
            throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnreadableBody, "The bank answered a payment without a state or an amount.");
        }

        return new BankTransfer(payment.PaymentId, payment.ClientReference, StatusOf(payment.State), payment.Amount.Minor, payment.Amount.Currency);
    }

    private static BankTransferStatus StatusOf(string state) => state switch
    {
        "booked" => BankTransferStatus.Settled,
        "rejected" => BankTransferStatus.Failed,
        "accepted" => BankTransferStatus.Pending,
        _ => throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnknownStatus, $"The bank answered an unknown payment state '{state}'."),
    };

    private static async Task<BankRejectedException> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Failure? failure = null;
        try
        {
            failure = await response.Content.ReadFromJsonAsync<Failure>(Json, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
        }

        var reason = failure?.Error?.Reason;
        return new BankRejectedException(
            string.IsNullOrWhiteSpace(reason) ? $"bank.http_{(int)response.StatusCode}" : $"bank.{reason}",
            $"The bank refused the request ({(int)response.StatusCode}).");
    }

    private sealed record Money(long Minor, string Currency);

    private sealed record Creditor(string Account);

    private sealed record PaymentOrder(string ClientReference, string Tenant, Money Amount, Creditor Creditor);

    private sealed record Payment(string PaymentId, string ClientReference, string State, Money? Amount);

    private sealed record StatementEntry(string ClientReference, string PaymentId, Money? Amount, DateTimeOffset BookedAt);

    private sealed record Statement(List<StatementEntry?>? Entries);

    private sealed record FailureDetail(string? Reason);

    private sealed record Failure(FailureDetail? Error);
}
