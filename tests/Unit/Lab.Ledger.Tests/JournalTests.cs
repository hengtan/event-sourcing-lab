using Lab.Ledger.Domain;

namespace Lab.Ledger.Tests;

public class JournalTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Customer = Guid.NewGuid();
    private static string Wallet => AccountCode.Wallet("uk", Customer, "GBP");
    private static string Clearing => AccountCode.Clearing("uk", "GBP");

    private static Lab.SharedKernel.Result<Journal> Make(string reference = "r-1", string tenant = "uk", string ccy = "GBP", params Posting[] lines) =>
        Journal.Create(reference, tenant, ccy, "memo", Now, lines);

    [Fact]
    public void A_balanced_journal_is_accepted()
    {
        Make("r-1", "uk", "GBP", new(Wallet, 100), new(Clearing, -100)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void An_unbalanced_journal_is_refused()
    {
        Make("r-1", "uk", "GBP", new(Wallet, 100), new(Clearing, -99)).Error.Code.ShouldBe("ledger.unbalanced");
    }

    [Fact]
    public void A_single_posting_is_refused()
    {
        Make("r-1", "uk", "GBP", new Posting(Wallet, 0)).Error.Code.ShouldBe("ledger.too_few_postings");
    }

    [Fact]
    public void A_zero_line_is_refused()
    {
        Make("r-1", "uk", "GBP", new(Wallet, 0), new(Clearing, 0)).Error.Code.ShouldBe("ledger.zero_amount");
    }

    [Fact]
    public void A_reference_is_required()
    {
        Make(" ", "uk", "GBP", new(Wallet, 1), new(Clearing, -1)).Error.Code.ShouldBe("ledger.reference_required");
    }

    [Fact]
    public void Currency_must_be_three_upper_case_letters()
    {
        Make("r", "uk", "gbp", new(Wallet, 1), new(Clearing, -1)).Error.Code.ShouldBe("ledger.invalid_currency");
    }

    [Fact]
    public void An_account_of_another_tenant_is_refused()
    {
        var other = AccountCode.Clearing("us", "GBP");
        Make("r", "uk", "GBP", new(Wallet, 1), new(other, -1)).Error.Code.ShouldBe("ledger.invalid_account");
    }

    [Fact]
    public void An_account_of_another_currency_is_refused()
    {
        var other = AccountCode.Clearing("uk", "USD");
        Make("r", "uk", "GBP", new(Wallet, 1), new(other, -1)).Error.Code.ShouldBe("ledger.invalid_account");
    }

    [Theory]
    [InlineData("wallet", true)]
    [InlineData("hold", true)]
    [InlineData("deposit", true)]
    [InlineData("merchant", true)]
    [InlineData("clearing", false)]
    [InlineData("reward", false)]
    [InlineData("suspense", false)]
    public void Only_accounts_that_owe_money_stay_non_negative(string kind, bool nonNegative)
    {
        AccountCode.MustStayNonNegative($"uk:{kind}:x:GBP").ShouldBe(nonNegative);
    }

    [Fact]
    public void The_suspense_account_of_a_tenant_is_a_valid_line_of_its_journals()
    {
        AccountCode.Suspense("uk", "GBP").ShouldBe("uk:suspense:incidents:GBP");
        Make("r", "uk", "GBP", new(Wallet, -7_00), new(AccountCode.Suspense("uk", "GBP"), 7_00)).IsSuccess.ShouldBeTrue();
        Make("r", "uk", "GBP", new(Wallet, -7_00), new(AccountCode.Suspense("us", "GBP"), 7_00)).Error.Code.ShouldBe("ledger.invalid_account");
    }

    [Fact]
    public void Reward_is_the_principal_times_the_basis_points()
    {
        TermDeposit.RewardFor(1_000_00, 250).ShouldBe(2_500);
    }

    [Theory]
    [InlineData("XYZ")]
    [InlineData("ABC")]
    public void A_currency_whose_exponent_is_unknown_is_refused(string ccy)
    {
        var wallet = AccountCode.Wallet("uk", Customer, ccy);
        var clearing = AccountCode.Clearing("uk", ccy);
        Make("r", "uk", ccy, new(wallet, 1), new(clearing, -1)).Error.Code.ShouldBe("ledger.invalid_currency");
    }

    [Fact]
    public void Lines_whose_sum_passes_the_long_range_are_summed_exactly_instead_of_throwing()
    {
        Make("r", "uk", "GBP", new(Wallet, long.MaxValue), new(Wallet, long.MaxValue), new(Clearing, -long.MaxValue), new(Clearing, -long.MaxValue))
            .IsSuccess.ShouldBeTrue();
        Make("r", "uk", "GBP", new(Wallet, long.MaxValue), new(Wallet, 1), new(Clearing, long.MinValue))
            .IsSuccess.ShouldBeTrue();
        Make("r", "uk", "GBP", new(Wallet, long.MaxValue), new(Wallet, long.MaxValue), new(Clearing, 2))
            .Error.Code.ShouldBe("ledger.unbalanced");
    }

    [Fact]
    public void Reward_on_a_huge_principal_does_not_wrap_around()
    {
        TermDeposit.RewardFor(long.MaxValue / 2, 5_000).ShouldBe(long.MaxValue / 4);
        TermDeposit.RewardFor(999, 250).ShouldBe(24);
    }

    [Fact]
    public void A_term_deposit_in_an_unknown_currency_is_refused()
    {
        TermDeposit.Open(Guid.NewGuid(), Customer, "uk", "XYZ", 100, 30, 100, "shop", Now).Error.Code.ShouldBe("ledger.invalid_currency");
        TermDeposit.Open(Guid.NewGuid(), Customer, "uk", "gbp", 100, 30, 100, "shop", Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void The_over_capture_ceiling_of_a_huge_authorization_does_not_wrap_around()
    {
        var payment = CardPayment.Authorize(Guid.NewGuid(), Customer, "uk", "GBP", long.MaxValue / 2, "shop", Now).Value;

        payment.MaxCapture(2_000).ShouldBe(long.MaxValue / 2 + long.MaxValue / 10);
        CardPayment.Authorize(Guid.NewGuid(), Customer, "uk", "GBP", long.MaxValue - 1, "shop", Now).Value.MaxCapture(2_000).ShouldBe(long.MaxValue);
        CardPayment.Authorize(Guid.NewGuid(), Customer, "uk", "XYZ", 100, "shop", Now).Error.Code.ShouldBe("ledger.invalid_currency");
    }
}
