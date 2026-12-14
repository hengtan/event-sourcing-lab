using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;

namespace Lab.Ledger.Tests;

/// <summary>
/// A balance is a 64-bit number of minor units. A journal that would push one past that range is refused whole, before anything is written,
/// instead of wrapping around to a huge negative (or positive) balance.
/// </summary>
public class OverflowTests
{
    private const string Tenant = "uk";
    private const string Ccy = "GBP";
    private static readonly DateTimeOffset Now = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    private static Journal Fund(string reference, Guid customer, long amount) => Books.FundWallet(reference, Tenant, customer, Ccy, amount, Now).Value;

    [Fact]
    public async Task A_journal_that_would_overflow_a_wallet_is_refused_and_nothing_is_persisted()
    {
        var store = new InMemoryJournalStore();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(Tenant, customer, Ccy);
        (await store.PostAsync(Fund("a", customer, long.MaxValue), default)).Value.ShouldBe(PostOutcome.Posted);
        var before = await store.BalancesAsync(Tenant, default);

        var refused = await store.PostAsync(Fund("b", customer, 1), default);

        refused.Error.ShouldBe(LedgerErrors.AmountOverflow);
        (await store.BalanceAsync(wallet, default)).ShouldBe(long.MaxValue);
        (await store.BalancesAsync(Tenant, default)).ShouldBe(before);
        (await store.ByReferenceAsync(Tenant, "b", default)).ShouldBeNull();
        (await store.JournalsAsync(wallet, default)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_journal_whose_own_lines_overflow_one_account_is_refused_even_when_it_balances()
    {
        var store = new InMemoryJournalStore();
        var wallet = AccountCode.Wallet(Tenant, Guid.NewGuid(), Ccy);
        var clearing = AccountCode.Clearing(Tenant, Ccy);
        var journal = Journal.Create("twice", Tenant, Ccy, "x", Now,
            [new(wallet, long.MaxValue), new(wallet, long.MaxValue), new(clearing, -long.MaxValue), new(clearing, -long.MaxValue)]).Value;

        (await store.PostAsync(journal, default)).Error.ShouldBe(LedgerErrors.AmountOverflow);

        (await store.BalancesAsync(Tenant, default)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    [InlineData(2026)]
    [InlineData(31337)]
    public async Task Random_huge_postings_either_land_exactly_or_are_refused_with_nothing_changed(int seed)
    {
        var rng = new Random(seed);
        var store = new InMemoryJournalStore();
        var customers = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var model = new Dictionary<string, Int128>(StringComparer.Ordinal);

        for (var step = 0; step < 400; step++)
        {
            var customer = customers[rng.Next(customers.Length)];
            var amount = rng.Next(3) switch
            {
                0 => rng.NextInt64(1, 1_000_00),
                1 => long.MaxValue - rng.NextInt64(0, 1_000),
                _ => rng.NextInt64(long.MaxValue / 4, long.MaxValue / 2),
            };
            var journal = rng.Next(2) == 0
                ? Fund($"f{step}", customer, amount)
                : Journal.Create($"s{step}", Tenant, Ccy, "spend", Now,
                    [new(AccountCode.Wallet(Tenant, customer, Ccy), -amount), new(AccountCode.Clearing(Tenant, Ccy), amount)]).Value;

            var after = new Dictionary<string, Int128>(model, StringComparer.Ordinal);
            foreach (var posting in journal.Postings)
            {
                after[posting.Account] = after.GetValueOrDefault(posting.Account) + posting.Amount;
            }

            var fits = after.Values.All(v => v >= long.MinValue && v <= long.MaxValue);
            var overdraws = after.Any(a => AccountCode.MustStayNonNegative(a.Key) && a.Value < 0);
            var before = await store.BalancesAsync(Tenant, default);

            var result = await store.PostAsync(journal, default);

            if (!fits)
            {
                result.Error.ShouldBe(LedgerErrors.AmountOverflow);
            }
            else if (overdraws)
            {
                result.Error.ShouldBe(LedgerErrors.InsufficientFunds);
            }
            else
            {
                result.Value.ShouldBe(PostOutcome.Posted);
                model = after;
            }

            if (result.IsFailure)
            {
                (await store.BalancesAsync(Tenant, default)).ShouldBe(before);
                (await store.ByReferenceAsync(Tenant, journal.Reference, default)).ShouldBeNull();
            }

            foreach (var (account, expected) in model)
            {
                (await store.BalanceAsync(account, default)).ShouldBe((long)expected);
            }

            model.Values.Aggregate(Int128.Zero, (sum, v) => sum + v).ShouldBe(Int128.Zero);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(99)]
    [InlineData(4096)]
    public void Applying_a_journal_matches_exact_arithmetic_or_refuses_it(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < 1_000; i++)
        {
            var wallet = AccountCode.Wallet(Tenant, Guid.NewGuid(), Ccy);
            var clearing = AccountCode.Clearing(Tenant, Ccy);
            var start = rng.NextInt64(long.MinValue, long.MaxValue);
            var amount = rng.NextInt64(1, long.MaxValue);
            var journal = Journal.Create("p", Tenant, Ccy, "x", Now, [new(clearing, amount), new(wallet, -amount)]).Value;

            var result = JournalRules.Apply(journal, a => a == clearing ? start : amount);

            var exact = (Int128)start + amount;
            if (exact > long.MaxValue)
            {
                result.Error.ShouldBe(LedgerErrors.AmountOverflow);
            }
            else
            {
                result.Value[clearing].ShouldBe((long)exact);
                result.Value[wallet].ShouldBe(0);
            }
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(77)]
    public void Money_arithmetic_throws_exactly_when_the_exact_result_does_not_fit(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < 2_000; i++)
        {
            var a = rng.NextInt64(long.MinValue, long.MaxValue);
            var b = rng.NextInt64(long.MinValue, long.MaxValue);
            var sum = (Int128)a + b;
            var difference = (Int128)a - b;

            if (sum < long.MinValue || sum > long.MaxValue)
            {
                Should.Throw<OverflowException>(() => Money.Of(a, Currency.GBP) + Money.Of(b, Currency.GBP));
            }
            else
            {
                (Money.Of(a, Currency.GBP) + Money.Of(b, Currency.GBP)).Minor.ShouldBe((long)sum);
            }

            if (difference < long.MinValue || difference > long.MaxValue)
            {
                Should.Throw<OverflowException>(() => Money.Of(a, Currency.GBP) - Money.Of(b, Currency.GBP));
            }
            else
            {
                (Money.Of(a, Currency.GBP) - Money.Of(b, Currency.GBP)).Minor.ShouldBe((long)difference);
            }
        }
    }

    [Fact]
    public async Task The_trial_balance_adds_up_balances_whose_partial_sums_do_not_fit_in_64_bits()
    {
        var h = new Harness();
        (await h.Journals.PostAsync(Fund("a", Guid.NewGuid(), long.MaxValue), default)).IsSuccess.ShouldBeTrue();
        (await h.Journals.PostAsync(Fund("b", Guid.NewGuid(), 1), default)).IsSuccess.ShouldBeTrue();
        (await h.Journals.BalanceAsync(AccountCode.Clearing(Tenant, Ccy), default)).ShouldBe(long.MinValue);

        (await h.Journals.PostAsync(Fund("c", Guid.NewGuid(), 1), default)).Error.ShouldBe(LedgerErrors.AmountOverflow);
        (await h.Balanced()).ShouldBeTrue();
    }
}
