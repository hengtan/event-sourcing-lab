using Lab.Providers.Aggregation;
using Lab.Providers.Payments;

namespace Lab.Providers.Tests;

/// <summary>An aggregator under test plus the one thing only a sandbox can do: conjure a public token without a browser.</summary>
public sealed record AggregatorRig(IAccountAggregator Aggregator, Func<Task<string>> NewPublicToken);

/// <summary>
/// What every account aggregator promises, written once. It runs on the simulated aggregator always, and on Plaid's sandbox when the user's own keys are set,
/// so the simulation is held to the same promises as the real thing.
/// </summary>
public static class AggregatorContract
{
    public static async Task A_link_token_is_issued_and_expires_in_the_future(AggregatorRig rig)
    {
        var token = await rig.Aggregator.CreateLinkTokenAsync("uk", "user-1", default);

        Check(!string.IsNullOrWhiteSpace(token.Token), "empty link token");
        Check(token.ExpiresAt > DateTimeOffset.UtcNow, "link token already expired");
    }

    public static async Task A_public_token_is_exchanged_once(AggregatorRig rig)
    {
        var publicToken = await rig.NewPublicToken();

        var item = await rig.Aggregator.ExchangePublicTokenAsync(publicToken, default);

        Check(!string.IsNullOrWhiteSpace(item.AccessToken) && !string.IsNullOrWhiteSpace(item.ItemId), "the exchange returned no access token");
        await ShouldRejectAsync(() => rig.Aggregator.ExchangePublicTokenAsync(publicToken, default), "a public token was exchanged twice");
    }

    public static async Task Accounts_come_back_in_minor_units_with_a_currency(AggregatorRig rig)
    {
        var item = await rig.Aggregator.ExchangePublicTokenAsync(await rig.NewPublicToken(), default);

        var accounts = await rig.Aggregator.GetAccountsAsync(item.AccessToken, default);

        Check(accounts.Count > 0, "no accounts");
        Check(accounts.All(a => a.Currency.Length == 3 && !string.IsNullOrWhiteSpace(a.AccountId)), "an account has no id or a malformed currency");
        Check(accounts.Select(a => a.AccountId).Distinct().Count() == accounts.Count, "duplicate account ids");
    }

    public static async Task Syncing_to_the_end_returns_every_transaction_once_and_a_repeat_returns_nothing(AggregatorRig rig)
    {
        var item = await rig.Aggregator.ExchangePublicTokenAsync(await rig.NewPublicToken(), default);

        var seen = new List<string>();
        string? cursor = null;
        TransactionSync page;
        do
        {
            page = await rig.Aggregator.SyncTransactionsAsync(item.AccessToken, cursor, default);
            seen.AddRange(page.Added.Select(t => t.TransactionId));
            cursor = page.NextCursor;
        }
        while (page.HasMore);

        Check(seen.Count > 0, "no transactions");
        Check(seen.Distinct().Count() == seen.Count, "a transaction came twice");
        var again = await rig.Aggregator.SyncTransactionsAsync(item.AccessToken, cursor, default);
        Check(again.Added.Count == 0 && !again.HasMore, "syncing from the last cursor returned something");
    }

    public static async Task An_unknown_access_token_is_refused(AggregatorRig rig)
    {
        await ShouldRejectAsync(() => rig.Aggregator.GetAccountsAsync("access-does-not-exist", default), "an unknown access token was accepted");
        await ShouldRejectAsync(() => rig.Aggregator.SyncTransactionsAsync("access-does-not-exist", null, default), "an unknown access token synced");
    }

    private static async Task ShouldRejectAsync(Func<Task> call, string what)
    {
        try
        {
            await call();
        }
        catch (ProviderRejectedException)
        {
            return;
        }

        throw new InvalidOperationException("Aggregator contract broken: " + what);
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Aggregator contract broken: " + what);
        }
    }
}

/// <summary>An aggregator-independent promise set for card processors. The reference prefix keeps repeated sandbox runs from colliding on idempotency keys.</summary>
public static class PaymentContract
{
    private static string Ref() => "ref-" + Guid.NewGuid().ToString("N");

    public static async Task A_charge_succeeds_and_echoes_what_was_asked(IPaymentProcessor processor)
    {
        var reference = Ref();

        var payment = await processor.ChargeAsync(new PaymentRequest(reference, 2_500, "GBP", FakePaymentProcessor.Visa), default);

        Check(payment.Status == PaymentStatus.Succeeded, $"status was {payment.Status}");
        Check(payment.AmountMinor == 2_500 && payment.Currency == "GBP" && payment.Reference == reference && payment.FailureCode is null, "the payment does not echo the request");
        Check(!string.IsNullOrWhiteSpace(payment.PaymentId), "no payment id");
    }

    public static async Task Charging_twice_with_the_same_reference_returns_the_same_payment(IPaymentProcessor processor)
    {
        var request = new PaymentRequest(Ref(), 1_000, "GBP", FakePaymentProcessor.Visa);

        var first = await processor.ChargeAsync(request, default);
        var second = await processor.ChargeAsync(request, default);

        Check(first.PaymentId == second.PaymentId, "a retry created a second payment");
    }

    public static async Task A_declined_card_fails_with_a_code_and_no_money_moves(IPaymentProcessor processor)
    {
        var payment = await processor.ChargeAsync(new PaymentRequest(Ref(), 1_000, "GBP", FakePaymentProcessor.Declined), default);

        Check(payment.Status == PaymentStatus.Failed, $"status was {payment.Status}");
        Check(payment.FailureCode == "card_declined", $"failure code was {payment.FailureCode}");
    }

    public static async Task The_same_reference_with_other_data_is_refused(IPaymentProcessor processor)
    {
        var reference = Ref();
        await processor.ChargeAsync(new PaymentRequest(reference, 1_000, "GBP", FakePaymentProcessor.Visa), default);

        try
        {
            await processor.ChargeAsync(new PaymentRequest(reference, 9_999, "GBP", FakePaymentProcessor.Visa), default);
        }
        catch (ProviderRejectedException ex)
        {
            Check(ex.Code == "idempotency_error", $"code was {ex.Code}");
            return;
        }

        throw new InvalidOperationException("Payment contract broken: a reused reference with a different amount was accepted.");
    }

    public static async Task A_refund_is_idempotent_by_reference_and_cannot_exceed_the_payment(IPaymentProcessor processor)
    {
        var payment = await processor.ChargeAsync(new PaymentRequest(Ref(), 3_000, "GBP", FakePaymentProcessor.Visa), default);
        var refundReference = Ref();

        var first = await processor.RefundAsync(payment.PaymentId, refundReference, 1_000, default);
        var second = await processor.RefundAsync(payment.PaymentId, refundReference, 1_000, default);

        Check(first.RefundId == second.RefundId && first.AmountMinor == 1_000 && first.Status == "succeeded", "the refund is not idempotent");
        try
        {
            await processor.RefundAsync(payment.PaymentId, Ref(), 999_999, default);
        }
        catch (ProviderRejectedException)
        {
            return;
        }

        throw new InvalidOperationException("Payment contract broken: a refund larger than the payment was accepted.");
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Payment contract broken: " + what);
        }
    }
}
