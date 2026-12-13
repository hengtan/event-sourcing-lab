using System.Security.Cryptography;
using System.Text;
using Lab.Banking;

namespace Lab.FakeBank.Api;

/// <summary>
/// A second wire protocol over the same engine, shaped like a different partner bank: payments instead of transfers, a bearer key,
/// money as an object, its own state names (accepted, booked, rejected) and its own error body. Same faults, same webhooks.
/// </summary>
public static class PaymentsV2
{
    public sealed record Money(long Minor, string Currency);

    public sealed record Creditor(string Account);

    public sealed record PaymentOrder(string ClientReference, string Tenant, Money Amount, Creditor Creditor);

    public sealed record Payment(string PaymentId, string ClientReference, string State, Money Amount);

    public sealed record StatementEntry(string ClientReference, string PaymentId, Money Amount, DateTimeOffset BookedAt);

    public sealed record Statement(IReadOnlyList<StatementEntry> Entries);

    public static void Map(WebApplication app, string apiKey)
    {
        bool Authorized(HttpContext http) =>
            http.Request.Headers.Authorization.ToString() is { } header
            && header.StartsWith("Bearer ", StringComparison.Ordinal)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header["Bearer ".Length..]), Encoding.UTF8.GetBytes(apiKey));

        IResult Refuse(string reason, int status) => Results.Json(new { error = new { reason } }, statusCode: status);

        app.MapPost("/v2/payments", (PaymentOrder order, HttpContext http, FakeBankEngine bank) =>
        {
            if (!Authorized(http))
            {
                return Refuse("unauthorized", StatusCodes.Status401Unauthorized);
            }

            bank.CountRequest();
            if (bank.Roll(bank.Chaos.FailBeforeRate))
            {
                return Refuse("unavailable", StatusCodes.Status503ServiceUnavailable);
            }

            var outcome = bank.Create(new BankTransferRequest(order.ClientReference, order.Tenant, order.Amount?.Currency ?? string.Empty, order.Amount?.Minor ?? 0, order.Creditor?.Account ?? string.Empty));
            switch (outcome.Kind)
            {
                case CreateKind.Rejected:
                    return Refuse(Reason(outcome.Code), StatusCodes.Status422UnprocessableEntity);
                case CreateKind.Conflict:
                    return Refuse(Reason(outcome.Code), StatusCodes.Status409Conflict);
            }

            if (bank.Roll(bank.Chaos.TimeoutAfterRate))
            {
                return Refuse("timeout", StatusCodes.Status504GatewayTimeout);
            }

            return Results.Json(Describe(bank.Describe(outcome.Record!)), statusCode: outcome.Kind == CreateKind.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        });

        app.MapGet("/v2/payments/{clientReference}", (string clientReference, HttpContext http, FakeBankEngine bank) =>
            !Authorized(http) ? Refuse("unauthorized", StatusCodes.Status401Unauthorized)
                : bank.Find(clientReference) is { } found ? Results.Ok(Describe(found)) : Refuse("not_found", StatusCodes.Status404NotFound));

        app.MapGet("/v2/statement", (HttpContext http, FakeBankEngine bank) =>
        {
            if (!Authorized(http))
            {
                return Refuse("unauthorized", StatusCodes.Status401Unauthorized);
            }

            bank.CountRequest();
            return bank.Roll(bank.Chaos.FailBeforeRate)
                ? Refuse("unavailable", StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(new Statement([.. bank.Statement().Select(l => new StatementEntry(l.Reference, l.TransferId, new Money(l.AmountMinor, l.Currency), l.BookedAt))]));
        });
    }

    private static string Reason(string? code) => (code ?? "bank.refused").Replace("bank.", string.Empty, StringComparison.Ordinal);

    private static Payment Describe(BankTransfer transfer) => new(
        transfer.TransferId,
        transfer.Reference,
        transfer.Status switch
        {
            BankTransferStatus.Settled => "booked",
            BankTransferStatus.Failed => "rejected",
            _ => "accepted",
        },
        new Money(transfer.AmountMinor, transfer.Currency));
}
