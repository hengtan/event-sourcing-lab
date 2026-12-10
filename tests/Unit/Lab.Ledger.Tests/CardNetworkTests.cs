using Lab.CardNetwork;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Lab.Ledger.Tests;

public class CardNetworkTests
{
    private const string Token = "tok_visa_1";

    private static (Harness H, CardNetworkProcessor P, Guid Customer) Setup(long funded)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        h.Sp.GetRequiredService<ICardDirectory>().ShouldBeOfType<InMemoryCardDirectory>().Register(Token, new CardHolder(Harness.Tenant, customer));
        h.Fund(customer, funded).GetAwaiter().GetResult();
        return (h, h.Sp.GetRequiredService<CardNetworkProcessor>(), customer);
    }

    private static NetworkAuthorization Auth(CardNetworkSimulator net, long amount) => net.Authorize(Token, amount, Harness.Ccy, "coffee");

    private static async Task<CardPayment?> Payment(Harness h, string networkRef) =>
        await h.Sp.GetRequiredService<Lab.EventSourcing.IAggregateRepository<CardPayment, Guid>>()
            .LoadAsync(CardNetworkProcessor.PaymentIdFor(Harness.Tenant, networkRef), default);

    private static async Task<IReadOnlyList<OpsItem>> Open(Harness h) =>
        (await h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default)).Where(i => i.Status != OpsStatus.Resolved).ToList();

    [Fact]
    public async Task A_clearing_for_the_authorized_amount_captures_it_and_the_batch_settles_it()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);
        var clearing = CardNetworkSimulator.Clear(auth);

        (await p.ApplyAsync(auth, default)).ShouldBe(NetworkOutcome.Applied);
        (await p.ApplyAsync(Harness.Tenant, clearing, default)).ShouldBe(NetworkOutcome.Applied);
        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Settle("b1", [clearing]), default)).ShouldAllBe(o => o == NetworkOutcome.Applied);

        (await Payment(h, auth.NetworkRef))!.Status.ShouldBe(CardPaymentStatus.Settled);
        (await h.Wallet(customer)).ShouldBe(60_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_clearing_above_the_authorization_is_covered_by_the_wallet_and_the_ledger_still_balances()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);

        await p.ApplyAsync(auth, default);
        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth, 45_00), default)).ShouldBe(NetworkOutcome.Applied);

        (await Payment(h, auth.NetworkRef))!.Captured.ShouldBe(45_00);
        (await h.Wallet(customer)).ShouldBe(55_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_clearing_above_the_authorization_with_an_empty_wallet_leaves_the_difference_as_a_receivable()
    {
        var (h, p, customer) = Setup(40_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);

        await p.ApplyAsync(auth, default);
        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth, 45_00), default)).ShouldBe(NetworkOutcome.Applied);

        (await h.Wallet(customer)).ShouldBe(0);
        Math.Abs(await h.Journals.BalanceAsync(AccountCode.CardReceivable(Harness.Tenant, Harness.Ccy), default)).ShouldBe(5_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_clearing_below_the_authorization_gives_the_difference_back()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);

        await p.ApplyAsync(auth, default);
        await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth, 25_00), default);

        (await h.Wallet(customer)).ShouldBe(75_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Duplicates_of_every_message_change_nothing()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);
        var clearing = CardNetworkSimulator.Clear(auth, 42_00);
        var batch = CardNetworkSimulator.Settle("b1", [clearing]);

        await p.ApplyAsync(auth, default);
        (await p.ApplyAsync(auth, default)).ShouldBe(NetworkOutcome.Duplicate);
        await p.ApplyAsync(Harness.Tenant, clearing, default);
        (await p.ApplyAsync(Harness.Tenant, clearing, default)).ShouldBe(NetworkOutcome.Duplicate);
        await p.ApplyAsync(Harness.Tenant, batch, default);
        (await p.ApplyAsync(Harness.Tenant, batch, default)).ShouldAllBe(o => o == NetworkOutcome.Duplicate);

        (await h.Wallet(customer)).ShouldBe(58_00);
        (await Open(h)).ShouldBeEmpty();
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_clearing_that_arrives_first_is_parked_and_applied_when_the_authorization_lands()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);

        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth), default)).ShouldBe(NetworkOutcome.Parked);
        (await Open(h)).ShouldHaveSingleItem().Kind.ShouldBe(NetworkOpsKinds.OrphanClearing);

        await p.ApplyAsync(auth, default);

        (await Payment(h, auth.NetworkRef))!.Status.ShouldBe(CardPaymentStatus.Captured);
        (await h.Wallet(customer)).ShouldBe(60_00);
        (await Open(h)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_clearing_with_no_authorization_stays_in_the_ops_queue()
    {
        var (h, p, _) = Setup(100_00);
        var ghost = new NetworkAuthorization("net-ghost", Token, 10_00, Harness.Ccy, "x");

        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(ghost), default)).ShouldBe(NetworkOutcome.Parked);

        (await Open(h)).ShouldHaveSingleItem().Subject.ShouldBe("net-ghost");
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_clearing_beyond_the_tolerance_is_flagged_and_moves_no_money()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);

        await p.ApplyAsync(auth, default);
        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth, 49_00), default)).ShouldBe(NetworkOutcome.Flagged);

        (await Payment(h, auth.NetworkRef))!.Status.ShouldBe(CardPaymentStatus.Authorized);
        (await Open(h)).ShouldHaveSingleItem().Kind.ShouldBe(NetworkOpsKinds.ClearingOverTolerance);
        (await h.Wallet(customer)).ShouldBe(60_00);
    }

    [Fact]
    public async Task A_second_clearing_with_another_amount_is_a_conflict_for_operations()
    {
        var (h, p, _) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);

        await p.ApplyAsync(auth, default);
        await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth, 40_00), default);
        (await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(auth, 41_00, "clr-other"), default)).ShouldBe(NetworkOutcome.Flagged);

        (await Open(h)).ShouldHaveSingleItem().Kind.ShouldBe(NetworkOpsKinds.ConflictingClearing);
    }

    [Fact]
    public async Task A_reversal_frees_the_hold_and_a_late_reversal_after_the_capture_is_ignored()
    {
        var (h, p, customer) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var reversed = Auth(net, 30_00);
        var captured = Auth(net, 20_00);

        await p.ApplyAsync(reversed, default);
        await p.ApplyAsync(captured, default);
        await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Clear(captured), default);

        (await p.ApplyAsync(Harness.Tenant, new NetworkReversal(reversed.NetworkRef), default)).ShouldBe(NetworkOutcome.Applied);
        (await p.ApplyAsync(Harness.Tenant, new NetworkReversal(captured.NetworkRef), default)).ShouldBe(NetworkOutcome.Ignored);

        (await Payment(h, captured.NetworkRef))!.Status.ShouldBe(CardPaymentStatus.Captured);
        (await h.Wallet(customer)).ShouldBe(80_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_settlement_line_that_disagrees_with_the_ledger_goes_to_operations()
    {
        var (h, p, _) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);
        var clearing = CardNetworkSimulator.Clear(auth, 38_00);

        await p.ApplyAsync(auth, default);
        await p.ApplyAsync(Harness.Tenant, clearing, default);
        var wrong = new NetworkSettlementBatch("b9", [new SettlementLine(auth.NetworkRef, 39_00)], 39_00);

        (await p.ApplyAsync(Harness.Tenant, wrong, default)).ShouldAllBe(o => o == NetworkOutcome.Flagged);

        (await Payment(h, auth.NetworkRef))!.Status.ShouldBe(CardPaymentStatus.Captured);
        (await Open(h)).ShouldHaveSingleItem().Kind.ShouldBe(NetworkOpsKinds.SettlementMismatch);
    }

    [Fact]
    public async Task A_batch_whose_total_does_not_match_its_lines_is_flagged()
    {
        var (h, p, _) = Setup(100_00);
        var net = new CardNetworkSimulator();
        var auth = Auth(net, 40_00);
        var clearing = CardNetworkSimulator.Clear(auth);

        await p.ApplyAsync(auth, default);
        await p.ApplyAsync(Harness.Tenant, clearing, default);
        await p.ApplyAsync(Harness.Tenant, CardNetworkSimulator.Settle("b2", [clearing], declaredTotal: 99_00), default);

        (await Open(h)).ShouldContain(i => i.Kind == NetworkOpsKinds.SettlementBatchTotal);
    }

    [Fact]
    public async Task An_unknown_card_is_declined_and_nothing_is_posted()
    {
        var (h, p, _) = Setup(100_00);
        var net = new CardNetworkSimulator();

        (await p.ApplyAsync(net.Authorize("tok_unknown", 10_00, Harness.Ccy, "x"), default)).ShouldBe(NetworkOutcome.Declined);

        (await h.Balanced()).ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Whatever_order_and_duplication_the_network_uses_the_ledger_balances_and_no_wallet_goes_negative(int seed)
    {
        var h = new Harness();
        var directory = h.Sp.GetRequiredService<ICardDirectory>().ShouldBeOfType<InMemoryCardDirectory>();
        var p = h.Sp.GetRequiredService<CardNetworkProcessor>();
        var net = new CardNetworkSimulator(seed);
        var rng = new Random(seed);
        var customers = new List<(string Token, Guid Id)>();
        for (var i = 0; i < 6; i++)
        {
            var id = Guid.NewGuid();
            var token = $"tok_{seed}_{i}";
            directory.Register(token, new CardHolder(Harness.Tenant, id));
            await h.Fund(id, rng.Next(20_00, 200_00));
            customers.Add((token, id));
        }

        var messages = new List<object>();
        var clearings = new List<NetworkClearing>();
        for (var i = 0; i < 60; i++)
        {
            var (token, _) = customers[rng.Next(customers.Count)];
            var auth = net.Authorize(token, rng.Next(1_00, 80_00), Harness.Ccy, "shop");
            messages.Add(auth);
            switch (rng.Next(4))
            {
                case 0:
                    break;
                case 1:
                    messages.Add(new NetworkReversal(auth.NetworkRef));
                    break;
                default:
                    var amount = (long)Math.Round(auth.AmountMinor * (0.6 + (rng.NextDouble() * 0.7)));
                    var clearing = CardNetworkSimulator.Clear(auth, Math.Max(amount, 1));
                    clearings.Add(clearing);
                    messages.Add(clearing);
                    break;
            }
        }

        messages.Add(CardNetworkSimulator.Settle("b-final", clearings));
        foreach (var message in net.WithDuplicates(net.Shuffle(messages), 0.3))
        {
            switch (message)
            {
                case NetworkAuthorization a: await p.ApplyAsync(a, default); break;
                case NetworkClearing c: await p.ApplyAsync(Harness.Tenant, c, default); break;
                case NetworkReversal r: await p.ApplyAsync(Harness.Tenant, r, default); break;
                case NetworkSettlementBatch b: await p.ApplyAsync(Harness.Tenant, b, default); break;
            }
        }

        (await h.Balanced()).ShouldBeTrue();
        foreach (var (_, id) in customers)
        {
            (await h.Wallet(id)).ShouldBeGreaterThanOrEqualTo(0);
        }
    }
}
