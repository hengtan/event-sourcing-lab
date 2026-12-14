using Lab.Application;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class DivergenceEvidenceTests
{
    private static RequestPayoutCommand Request(Guid customer, long amount) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, "GB29NWBK60161331926819", Guid.NewGuid().ToString());

    private static EvidenceQuery ByItem(Guid id, DateTimeOffset? asOf = null, long? revision = null, int maxEvents = EvidenceBounds.DefaultEvents) =>
        new(id, null, null, asOf, revision, maxEvents, EvidenceBounds.DefaultWindowHours);

    private static EvidenceQuery ByReference(string reference, DateTimeOffset asOf) =>
        new(null, Harness.Ccy, reference, asOf, null, EvidenceBounds.DefaultEvents, EvidenceBounds.DefaultWindowHours);

    private static DivergenceEvidenceService Service(Harness h) => h.Sp.CreateScope().ServiceProvider.GetRequiredService<DivergenceEvidenceService>();

    private static async Task<DivergenceEvidence> Evidence(Harness h, EvidenceQuery query, string tenant = Harness.Tenant)
    {
        var result = await Service(h).GetAsync(tenant, query, default);
        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.Code : null);
        return result.Value;
    }

    private static async Task<OpsItem> ReconcileOne(Harness h)
    {
        await h.Sp.GetRequiredService<ReconciliationService>().RunAsync(Harness.Tenant, Harness.Ccy, default);
        return (await h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default)).ShouldHaveSingleItem();
    }

    private static async Task<Guid> SettledEverywhere(Harness h, long amount)
    {
        var customer = Guid.NewGuid();
        await h.Fund(customer, amount * 2);
        h.Bank.Mode = BankMode.SettleNow;
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, amount))).Value;
        h.Time.Advance(TimeSpan.FromMinutes(10));
        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", amount, Harness.Ccy, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        return id;
    }

    [Fact]
    public async Task A_settlement_the_book_missed_is_rebuilt_as_it_stood_when_the_item_opened_even_after_it_healed()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;
        h.Bank.SettleSilently(id.ToString("N"));
        h.Time.Advance(TimeSpan.FromHours(1));
        var item = await ReconcileOne(h);
        h.Time.Advance(TimeSpan.FromHours(2));
        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", 200_00, Harness.Ccy, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        var then = await Evidence(h, ByItem(item.Id));
        var now = await Evidence(h, ByItem(item.Id, h.Time.GetUtcNow()));

        then.Kind.ShouldBe(nameof(DivergenceKind.StatusMismatch));
        then.AsOf.ShouldBe(item.OpenedAt);
        then.Payout!.StatusAsOf.ShouldBe(nameof(PayoutStatus.Submitted));
        then.BookSettledMinor.ShouldBeNull();
        then.ClearingBalanceAsOfMinor.ShouldBe(-500_00);
        then.BankLine!.AmountMinor.ShouldBe(200_00);
        then.Payout.Events[^1].Applied.ShouldBeFalse();
        then.PayoutJournals.Single(j => j.Reference.EndsWith(":settle", StringComparison.Ordinal)).AfterAsOf.ShouldBeTrue();

        now.Payout!.StatusAsOf.ShouldBe(nameof(PayoutStatus.Settled));
        now.BookSettledMinor.ShouldBe(200_00);
        now.ClearingBalanceAsOfMinor.ShouldBe(-500_00 + 200_00);
    }

    [Fact]
    public async Task A_revision_stops_the_replay_even_when_the_instant_is_later()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 100_00);

        var atZero = await Evidence(h, new EvidenceQuery(null, Harness.Ccy, id.ToString("N"), h.Time.GetUtcNow(), 0, 10, 24));

        atZero.Payout!.StatusAsOf.ShouldBe(nameof(PayoutStatus.Requested));
        atZero.Payout.EventsApplied.ShouldBe(1);
        atZero.Payout.LastRevisionApplied.ShouldBe(0);
        atZero.Payout.EventsTotal.ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task A_fee_the_bank_took_is_an_amount_mismatch_with_both_amounts()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 150_00);
        h.Bank.Hidden.Add(id.ToString("N"));
        h.Bank.Extra.Add(new BankStatementLine(id.ToString("N"), "tr_1", 149_25, Harness.Ccy, DateTimeOffset.UnixEpoch));
        var item = await ReconcileOne(h);

        var evidence = await Evidence(h, ByItem(item.Id));

        evidence.Kind.ShouldBe(nameof(DivergenceKind.AmountMismatch));
        (evidence.BookSettledMinor, evidence.BankLine!.AmountMinor).ShouldBe((150_00L, 149_25L));
    }

    [Fact]
    public async Task Without_an_item_the_kind_comes_from_the_same_comparison_the_reconciliation_runs()
    {
        var h = new Harness();
        var ghost = Guid.NewGuid().ToString("N");
        h.Bank.Extra.Add(new BankStatementLine(ghost, "tr_x", 77_00, Harness.Ccy, DateTimeOffset.UnixEpoch));
        var settled = await SettledEverywhere(h, 50_00);

        (await Evidence(h, ByReference(ghost, h.Time.GetUtcNow()))).Kind.ShouldBe(nameof(DivergenceKind.UnknownAtLedger));
        (await Evidence(h, ByReference(settled.ToString("N"), h.Time.GetUtcNow()))).Kind.ShouldBe("None");
    }

    [Fact]
    public async Task Another_tenants_item_is_not_found_and_its_payout_is_invisible()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 100_00);
        h.Bank.Hidden.Add(id.ToString("N"));
        var item = await ReconcileOne(h);

        (await Service(h).GetAsync("us", ByItem(item.Id), default)).Error.ShouldBe(OpsErrors.NotFound);
        var foreign = await Evidence(h, ByReference(id.ToString("N"), h.Time.GetUtcNow()), "us");
        foreign.Payout.ShouldBeNull();
        foreign.PayoutJournals.ShouldBeEmpty();
        foreign.ClearingBalanceAsOfMinor.ShouldBe(0);
    }

    [Theory]
    [InlineData(0, 24)]
    [InlineData(EvidenceBounds.MaxEvents + 1, 24)]
    [InlineData(10, 0)]
    [InlineData(10, EvidenceBounds.MaxWindowHours + 1)]
    public async Task Bounds_outside_the_ceiling_are_refused(int maxEvents, int windowHours)
    {
        var h = new Harness();

        var result = await Service(h).GetAsync(Harness.Tenant, new EvidenceQuery(Guid.NewGuid(), null, null, null, null, maxEvents, windowHours), default);

        result.Error.ShouldBe(EvidenceErrors.BoundsExceeded);
    }

    [Fact]
    public async Task The_lists_are_cut_at_the_bound_and_say_so()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 10_00);
        await SettledEverywhere(h, 20_00);

        var evidence = await Evidence(h, new EvidenceQuery(null, Harness.Ccy, id.ToString("N"), h.Time.GetUtcNow(), null, 1, 24));

        evidence.Payout!.Events.Count.ShouldBe(1);
        evidence.ClearingJournalsNearby.Count.ShouldBe(1);
        evidence.Truncated.ShouldBeTrue();
        evidence.ClearingBalanceAsOfMinor.ShouldBe(-(20_00 + 40_00) + 10_00 + 20_00);
    }

    [Fact]
    public async Task An_instant_at_the_edge_of_the_calendar_is_refused_instead_of_overflowing_the_window()
    {
        var h = new Harness();

        (await Service(h).GetAsync(Harness.Tenant, ByReference("abc", DateTimeOffset.MinValue), default)).Error.ShouldBe(EvidenceErrors.AsOfOutOfRange);
        (await Service(h).GetAsync(Harness.Tenant, ByReference("abc", DateTimeOffset.MaxValue), default)).Error.ShouldBe(EvidenceErrors.AsOfOutOfRange);
    }

    [Fact]
    public async Task A_target_is_required()
    {
        var h = new Harness();

        (await Service(h).GetAsync(Harness.Tenant, new EvidenceQuery(null, null, "abc", null, null, 10, 24), default)).Error.ShouldBe(EvidenceErrors.TargetRequired);
    }

    [Fact]
    public async Task Gathering_evidence_moves_no_money_writes_no_event_and_touches_no_item_even_when_the_bank_is_unreadable()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 100_00);
        h.Bank.Hidden.Add(id.ToString("N"));
        var item = await ReconcileOne(h);
        var store = h.Sp.GetRequiredService<InMemoryEventStore>();
        var stream = StreamId.For(Lab.Ledger.Application.ServiceCollectionExtensions.PayoutCategory, id);
        var balances = await h.Journals.BalancesAsync(Harness.Tenant, default);
        var events = (await store.ReadStreamAsync(stream, 0, default)).Count;
        var items = await h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default);
        var bankCalls = h.Bank.Calls;

        await Evidence(h, ByItem(item.Id));
        h.Bank.Mode = BankMode.Garbage;
        var unreadable = await Evidence(h, ByReference(id.ToString("N"), h.Time.GetUtcNow()));

        unreadable.BankStatement.ShouldBe("unreadable");
        unreadable.Kind.ShouldBe("Unknown");
        (await h.Journals.BalancesAsync(Harness.Tenant, default)).ShouldBe(balances);
        (await store.ReadStreamAsync(stream, 0, default)).Count.ShouldBe(events);
        (await h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default)).ShouldBe(items);
        h.Bank.Calls.ShouldBe(bankCalls);
    }
}
