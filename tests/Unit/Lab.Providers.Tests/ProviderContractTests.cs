using Lab.Providers.Aggregation;
using Lab.Providers.Payments;
using Lab.TestSupport;

namespace Lab.Providers.Tests;

public class AggregatorContractOnTheSimulatorTests
{
    private static AggregatorRig Rig()
    {
        var fake = new FakeAggregator(TimeProvider.System);
        return new AggregatorRig(fake, () => Task.FromResult(fake.NewPublicToken()));
    }

    [Fact]
    public Task A_link_token_is_issued_and_expires_in_the_future() => AggregatorContract.A_link_token_is_issued_and_expires_in_the_future(Rig());

    [Fact]
    public Task A_public_token_is_exchanged_once() => AggregatorContract.A_public_token_is_exchanged_once(Rig());

    [Fact]
    public Task Accounts_come_back_in_minor_units_with_a_currency() => AggregatorContract.Accounts_come_back_in_minor_units_with_a_currency(Rig());

    [Fact]
    public Task Syncing_to_the_end_returns_every_transaction_once_and_a_repeat_returns_nothing() =>
        AggregatorContract.Syncing_to_the_end_returns_every_transaction_once_and_a_repeat_returns_nothing(Rig());

    [Fact]
    public Task An_unknown_access_token_is_refused() => AggregatorContract.An_unknown_access_token_is_refused(Rig());
}

/// <summary>The same contract against Plaid's own sandbox. Skipped unless PLAID_CLIENT_ID and PLAID_SECRET (sandbox) are set.</summary>
public class AggregatorContractOnPlaidSandboxTests
{
    private static AggregatorRig Rig()
    {
        var plaid = new PlaidAggregator(
            new HttpClient { BaseAddress = new Uri(PlaidAggregator.SandboxBaseUrl) },
            Environment.GetEnvironmentVariable("PLAID_CLIENT_ID")!, Environment.GetEnvironmentVariable("PLAID_SECRET")!);
        return new AggregatorRig(plaid, () => plaid.CreateSandboxPublicTokenAsync("ins_109508", default));
    }

    [RequiresEnvFact("PLAID_CLIENT_ID", "PLAID_SECRET")]
    public Task A_link_token_is_issued_and_expires_in_the_future() => AggregatorContract.A_link_token_is_issued_and_expires_in_the_future(Rig());

    [RequiresEnvFact("PLAID_CLIENT_ID", "PLAID_SECRET")]
    public Task A_public_token_is_exchanged_once() => AggregatorContract.A_public_token_is_exchanged_once(Rig());

    [RequiresEnvFact("PLAID_CLIENT_ID", "PLAID_SECRET")]
    public Task Accounts_come_back_in_minor_units_with_a_currency() => AggregatorContract.Accounts_come_back_in_minor_units_with_a_currency(Rig());

    [RequiresEnvFact("PLAID_CLIENT_ID", "PLAID_SECRET")]
    public Task Syncing_to_the_end_returns_every_transaction_once_and_a_repeat_returns_nothing() =>
        AggregatorContract.Syncing_to_the_end_returns_every_transaction_once_and_a_repeat_returns_nothing(Rig());

    [RequiresEnvFact("PLAID_CLIENT_ID", "PLAID_SECRET")]
    public Task An_unknown_access_token_is_refused() => AggregatorContract.An_unknown_access_token_is_refused(Rig());
}

public class PaymentContractOnTheSimulatorTests
{
    private static FakePaymentProcessor Processor() => new(TimeProvider.System);

    [Fact]
    public Task A_charge_succeeds_and_echoes_what_was_asked() => PaymentContract.A_charge_succeeds_and_echoes_what_was_asked(Processor());

    [Fact]
    public Task Charging_twice_with_the_same_reference_returns_the_same_payment() => PaymentContract.Charging_twice_with_the_same_reference_returns_the_same_payment(Processor());

    [Fact]
    public Task A_declined_card_fails_with_a_code_and_no_money_moves() => PaymentContract.A_declined_card_fails_with_a_code_and_no_money_moves(Processor());

    [Fact]
    public Task The_same_reference_with_other_data_is_refused() => PaymentContract.The_same_reference_with_other_data_is_refused(Processor());

    [Fact]
    public Task A_refund_is_idempotent_by_reference_and_cannot_exceed_the_payment() =>
        PaymentContract.A_refund_is_idempotent_by_reference_and_cannot_exceed_the_payment(Processor());
}

/// <summary>The same contract against Stripe's test mode. Skipped unless STRIPE_TEST_SECRET_KEY is set, and refuses to run with anything but an sk_test_ key.</summary>
public class PaymentContractOnStripeTestModeTests
{
    private static StripePaymentProcessor Processor()
    {
        var key = Environment.GetEnvironmentVariable("STRIPE_TEST_SECRET_KEY")!;
        if (!key.StartsWith("sk_test_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refusing to run: STRIPE_TEST_SECRET_KEY must be a test-mode key (sk_test_...). A live key is never used by a test.");
        }

        return new StripePaymentProcessor(new HttpClient { BaseAddress = new Uri(StripePaymentProcessor.BaseUrl) }, key);
    }

    [RequiresEnvFact("STRIPE_TEST_SECRET_KEY")]
    public Task A_charge_succeeds_and_echoes_what_was_asked() => PaymentContract.A_charge_succeeds_and_echoes_what_was_asked(Processor());

    [RequiresEnvFact("STRIPE_TEST_SECRET_KEY")]
    public Task Charging_twice_with_the_same_reference_returns_the_same_payment() => PaymentContract.Charging_twice_with_the_same_reference_returns_the_same_payment(Processor());

    [RequiresEnvFact("STRIPE_TEST_SECRET_KEY")]
    public Task A_declined_card_fails_with_a_code_and_no_money_moves() => PaymentContract.A_declined_card_fails_with_a_code_and_no_money_moves(Processor());

    [RequiresEnvFact("STRIPE_TEST_SECRET_KEY")]
    public Task The_same_reference_with_other_data_is_refused() => PaymentContract.The_same_reference_with_other_data_is_refused(Processor());

    [RequiresEnvFact("STRIPE_TEST_SECRET_KEY")]
    public Task A_refund_is_idempotent_by_reference_and_cannot_exceed_the_payment() =>
        PaymentContract.A_refund_is_idempotent_by_reference_and_cannot_exceed_the_payment(Processor());
}
