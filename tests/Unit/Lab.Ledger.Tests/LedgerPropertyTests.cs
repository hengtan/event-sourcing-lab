using Lab.Banking;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class LedgerPropertyTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(42)]
    [InlineData(2026)]
    public async Task Random_sequences_never_unbalance_the_book_or_overdraw_a_wallet(int seed)
    {
        var rng = new Random(seed);
        var h = new Harness();
        var customers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var deposits = new List<Guid>();
        var cards = new List<Guid>();
        var payouts = new List<(Guid Id, long Amount)>();

        for (var step = 0; step < 300; step++)
        {
            var customer = customers[rng.Next(customers.Length)];
            switch (rng.Next(11))
            {
                case 0:
                    await h.Send<FundWalletCommand, Unit>(new(Harness.Tenant, customer, Harness.Ccy, rng.Next(1, 500_00), Guid.NewGuid().ToString()));
                    break;
                case 1:
                    var d = await h.Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, rng.Next(1, 800_00), rng.Next(1, 120), rng.Next(0, 500), "acme", Guid.NewGuid().ToString()));
                    if (d.IsSuccess)
                    {
                        deposits.Add(d.Value);
                    }

                    break;
                case 2 when deposits.Count > 0:
                    await h.Send<RedeemDepositCommand, Unit>(new(deposits[rng.Next(deposits.Count)], Guid.NewGuid().ToString()));
                    break;
                case 3:
                    var c = await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, rng.Next(1, 300_00), "shop", Guid.NewGuid().ToString()));
                    if (c.IsSuccess)
                    {
                        cards.Add(c.Value);
                    }

                    break;
                case 4 when cards.Count > 0:
                    await h.Send<CaptureCardCommand, Unit>(new(cards[rng.Next(cards.Count)], rng.Next(1, 300_00), Guid.NewGuid().ToString()));
                    break;
                case 5 when cards.Count > 0:
                    await h.Send<SettleCardCommand, Unit>(new(cards[rng.Next(cards.Count)], Guid.NewGuid().ToString()));
                    break;
                case 6 when cards.Count > 0:
                    await h.Send<ReverseCardCommand, Unit>(new(cards[rng.Next(cards.Count)], Guid.NewGuid().ToString()));
                    break;
                case 7 when cards.Count > 0:
                    await h.Send<RefundCardCommand, Unit>(new(cards[rng.Next(cards.Count)], Guid.NewGuid().ToString()));
                    break;
                case 9:
                    var amount = rng.Next(1, 400_00);
                    var payout = await h.Send<RequestPayoutCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, amount, "dest", Guid.NewGuid().ToString()));
                    if (payout.IsSuccess)
                    {
                        payouts.Add((payout.Value, amount));
                    }

                    break;
                case 10 when payouts.Count > 0:
                    var (payoutId, payoutAmount) = payouts[rng.Next(payouts.Count)];
                    var type = new[] { BankEventTypes.Created, BankEventTypes.Settled, BankEventTypes.Failed }[rng.Next(3)];
                    await h.Send<ApplyBankEventCommand, Unit>(new(type, payoutId.ToString("N"), "tr", payoutAmount, Harness.Ccy, Guid.NewGuid().ToString()));
                    break;
                case 8:
                    h.Time.Advance(TimeSpan.FromDays(rng.Next(1, 40)));
                    break;
            }

            var trial = await h.Sp.GetRequiredService<ILedgerQueries>().TrialBalanceAsync(Harness.Tenant, default);
            trial.SumMinor.ShouldBe(0, $"seed {seed} step {step}: the book is not balanced");
            trial.Balances.Where(b => AccountCode.MustStayNonNegative(b.Key)).ShouldAllBe(b => b.Value >= 0, $"seed {seed} step {step}");
        }
    }

    [Fact]
    public async Task Balances_equal_the_sum_of_the_postings()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        await h.Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 300_00, 30, 100, "acme", "k"));
        var account = AccountCode.Wallet(Harness.Tenant, customer, Harness.Ccy);

        var journals = await h.Journals.JournalsAsync(account, default);
        var recomputed = journals.SelectMany(j => j.Postings).Where(p => p.Account == account).Sum(p => p.Amount);

        (await h.Journals.BalanceAsync(account, default)).ShouldBe(recomputed);
    }

    [Fact]
    public async Task Posting_the_same_journal_twice_changes_nothing()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var journal = Books.FundWallet("ref-1", Harness.Tenant, customer, Harness.Ccy, 10_00, h.Time.GetUtcNow()).Value;

        (await h.Journals.PostAsync(journal, default)).Value.ShouldBe(PostOutcome.Posted);
        (await h.Journals.PostAsync(journal, default)).Value.ShouldBe(PostOutcome.Duplicate);

        (await h.Wallet(customer)).ShouldBe(10_00);
    }

    [Fact]
    public async Task Reusing_a_reference_for_different_lines_is_a_conflict()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var first = Books.FundWallet("ref-1", Harness.Tenant, customer, Harness.Ccy, 10_00, h.Time.GetUtcNow()).Value;
        var other = Books.FundWallet("ref-1", Harness.Tenant, customer, Harness.Ccy, 99_00, h.Time.GetUtcNow()).Value;
        await h.Journals.PostAsync(first, default);

        (await h.Journals.PostAsync(other, default)).Error.Code.ShouldBe("ledger.reference_reused");
        (await h.Wallet(customer)).ShouldBe(10_00);
    }

    [Fact]
    public async Task Concurrent_journals_never_overdraw_a_wallet()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 30_00, "shop", $"k{i}"))));

        results.Count(r => r.IsSuccess).ShouldBe(3);
        (await h.Wallet(customer)).ShouldBe(10_00);
        (await h.Balanced()).ShouldBeTrue();
    }
}
