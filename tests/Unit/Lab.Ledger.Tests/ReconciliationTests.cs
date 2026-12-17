using Lab.Banking;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Messaging;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class ReconcilerTests
{
    private static readonly Func<string, bool> NoPayout = _ => false;

    [Fact]
    public void A_book_that_matches_the_bank_has_no_divergence() =>
        Reconciler.Compare([new("a", 100), new("b", 250)], [new("b", 250), new("a", 100)], NoPayout).ShouldBeEmpty();

    [Fact]
    public void A_transfer_only_the_bank_knows_and_nobody_asked_for_is_unknown()
    {
        var found = Reconciler.Compare([new("ghost", 900)], [], NoPayout).ShouldHaveSingleItem();

        found.Kind.ShouldBe(DivergenceKind.UnknownAtLedger);
        found.BankMinor.ShouldBe(900);
    }

    [Fact]
    public void A_transfer_the_bank_settled_for_a_payout_we_still_hold_is_a_status_mismatch() =>
        Reconciler.Compare([new("p1", 500)], [], r => r == "p1").ShouldHaveSingleItem().Kind.ShouldBe(DivergenceKind.StatusMismatch);

    [Fact]
    public void A_payout_we_settled_that_the_bank_never_did_is_missing_at_the_bank()
    {
        var found = Reconciler.Compare([], [new("p1", 500)], NoPayout).ShouldHaveSingleItem();

        found.Kind.ShouldBe(DivergenceKind.MissingAtBank);
        found.BookMinor.ShouldBe(500);
    }

    [Fact]
    public void Two_sides_that_settled_for_different_amounts_are_an_amount_mismatch()
    {
        var found = Reconciler.Compare([new("p1", 500)], [new("p1", 450)], NoPayout).ShouldHaveSingleItem();

        found.Kind.ShouldBe(DivergenceKind.AmountMismatch);
        (found.BookMinor, found.BankMinor).ShouldBe((450L, 500L));
    }

    [Fact]
    public void Every_difference_is_reported_in_a_stable_order()
    {
        var bank = new BankEntry[] { new("z", 1), new("a", 2), new("m", 3) };
        var book = new BookEntry[] { new("m", 9), new("q", 4) };

        var found = Reconciler.Compare(bank, book, NoPayout);

        found.Select(d => (d.Kind, d.Subject)).ShouldBe(
        [
            (DivergenceKind.UnknownAtLedger, "a"), (DivergenceKind.AmountMismatch, "m"), (DivergenceKind.UnknownAtLedger, "z"), (DivergenceKind.MissingAtBank, "q"),
        ]);
    }
}

public class OpsItemTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private static OpsItem Fresh(string kind = nameof(DivergenceKind.StatusMismatch)) => OpsItem.Open("uk", kind, "p1", "detail", T0);

    [Fact]
    public void The_same_problem_always_has_the_same_id() =>
        OpsItem.IdFor("uk", "k", "s").ShouldBe(OpsItem.IdFor("uk", "k", "s"));

    [Fact]
    public void A_different_tenant_or_subject_is_a_different_item()
    {
        OpsItem.IdFor("uk", "k", "s").ShouldNotBe(OpsItem.IdFor("us", "k", "s"));
        OpsItem.IdFor("uk", "k", "s").ShouldNotBe(OpsItem.IdFor("uk", "k", "t"));
    }

    [Theory]
    [InlineData(nameof(DivergenceKind.StatusMismatch), 4)]
    [InlineData(nameof(DivergenceKind.AmountMismatch), 4)]
    [InlineData(nameof(DivergenceKind.MissingAtBank), 4)]
    [InlineData(nameof(DivergenceKind.UnknownAtLedger), 8)]
    [InlineData(OpsItem.DeadLetterKind, 24)]
    [InlineData(BookIntegrityKinds.BalanceDrift, 4)]
    [InlineData(BookIntegrityKinds.UnbalancedJournal, 4)]
    public void Every_kind_has_a_deadline_from_the_moment_it_opens(string kind, int hours) =>
        Fresh(kind).DueAt.ShouldBe(T0.AddHours(hours));

    [Fact]
    public void Nobody_can_close_an_item_nobody_owns()
    {
        var result = Fresh().Resolve("fixed", "ana", T0);

        result.Error.ShouldBe(OpsErrors.NeedsOwner);
    }

    [Fact]
    public void An_owner_is_required_to_take_it() =>
        Fresh().Assign(" ", "ana", T0).Error.ShouldBe(OpsErrors.OwnerRequired);

    [Fact]
    public void A_written_reason_is_required_to_close_it()
    {
        var owned = Fresh().Assign("ana", "ana", T0).Value;

        owned.Resolve("", "ana", T0).Error.ShouldBe(OpsErrors.ResolutionRequired);
    }

    [Fact]
    public void Taking_then_closing_leaves_the_whole_story()
    {
        var item = Fresh().Assign("ana", "boss", T0.AddMinutes(5)).Value.Resolve("Asked the bank to resend the webhook.", "ana", T0.AddHours(1)).Value;

        item.Status.ShouldBe(OpsStatus.Resolved);
        item.Owner.ShouldBe("ana");
        item.ClosedInTime.ShouldBeTrue();
        item.History.Select(h => h.Action).ShouldBe(["opened", "assigned", "resolved"]);
        item.History.Select(h => h.Actor).ShouldBe(["system", "boss", "ana"]);
        item.Version.ShouldBe(3);
    }

    [Fact]
    public void Closing_after_the_deadline_is_not_closing_in_time()
    {
        var item = Fresh().Assign("ana", "ana", T0).Value.Resolve("done", "ana", T0.AddHours(5)).Value;

        item.ClosedInTime.ShouldBeFalse();
    }

    [Fact]
    public void An_open_item_is_overdue_only_after_its_deadline()
    {
        var item = Fresh();

        item.IsOverdue(T0.AddHours(4)).ShouldBeFalse();
        item.IsOverdue(T0.AddHours(4).AddSeconds(1)).ShouldBeTrue();
        item.Assign("ana", "ana", T0).Value.Resolve("ok", "ana", T0).Value.IsOverdue(T0.AddDays(9)).ShouldBeFalse();
    }

    [Fact]
    public void A_resolved_item_cannot_be_taken_or_closed_again()
    {
        var done = Fresh().Assign("ana", "ana", T0).Value.Resolve("ok", "ana", T0).Value;

        done.Assign("bob", "bob", T0).Error.ShouldBe(OpsErrors.AlreadyResolved);
        done.Resolve("again", "bob", T0).Error.ShouldBe(OpsErrors.AlreadyResolved);
    }

    [Fact]
    public void Taking_it_again_as_the_same_owner_changes_nothing()
    {
        var taken = Fresh().Assign("ana", "ana", T0).Value;

        var again = taken.Assign("ana", "ana", T0.AddMinutes(9)).Value;

        again.ShouldBeSameAs(taken);
    }

    [Fact]
    public void Closing_it_again_with_the_same_words_changes_nothing()
    {
        var done = Fresh().Assign("ana", "ana", T0).Value.Resolve("fixed", "ana", T0).Value;

        done.Resolve("fixed", "ana", T0.AddHours(2)).Value.ShouldBeSameAs(done);
    }

    [Fact]
    public void Handing_it_to_someone_else_is_recorded()
    {
        var item = Fresh().Assign("ana", "ana", T0).Value.Assign("bob", "ana", T0.AddHours(1)).Value;

        item.Owner.ShouldBe("bob");
        item.History.Select(h => h.Note).ShouldBe(["detail", "ana", "bob"]);
    }

    [Fact]
    public void Reopening_gives_a_fresh_deadline_and_keeps_the_owner_and_the_history()
    {
        var done = Fresh().Assign("ana", "ana", T0).Value.Resolve("ok", "ana", T0.AddHours(1)).Value;

        var again = done.Reopen("back again", T0.AddDays(1));

        again.Status.ShouldBe(OpsStatus.InProgress);
        again.Owner.ShouldBe("ana");
        again.DueAt.ShouldBe(T0.AddDays(1).AddHours(4));
        again.Resolution.ShouldBeNull();
        again.History.Count.ShouldBe(4);
    }
}

public class OpsServiceTests
{
    private static (OpsService Ops, FakeTime Time, IOpsStore Store) Make()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero));
        var store = new Lab.Ledger.Infrastructure.InMemoryOpsStore();
        return (new OpsService(store, time), time, store);
    }

    [Fact]
    public async Task Detecting_the_same_problem_twice_opens_one_item()
    {
        var (ops, _, store) = Make();

        var first = await ops.DetectAsync("uk", "StatusMismatch", "p1", "d", default);
        var second = await ops.DetectAsync("uk", "StatusMismatch", "p1", "d", default);

        first.Opened.ShouldBeTrue();
        second.Opened.ShouldBeFalse();
        (await store.ListAsync("uk", null, default)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_problem_that_comes_back_after_being_closed_reopens_the_same_item()
    {
        var (ops, time, store) = Make();
        var id = (await ops.DetectAsync("uk", "StatusMismatch", "p1", "d", default)).Item.Id;
        (await ops.AssignAsync("uk", id, "ana", "ana", default)).IsSuccess.ShouldBeTrue();
        (await ops.ResolveAsync("uk", id, "fixed", "ana", default)).IsSuccess.ShouldBeTrue();
        time.Advance(TimeSpan.FromDays(1));

        var back = await ops.DetectAsync("uk", "StatusMismatch", "p1", "again", default);

        back.Opened.ShouldBeTrue();
        back.Item.Id.ShouldBe(id);
        (await store.ListAsync("uk", null, default)).Count.ShouldBe(1);
        back.Item.Detail.ShouldBe("again");
    }

    [Fact]
    public async Task Two_people_changing_the_same_item_cannot_both_win()
    {
        var (ops, _, store) = Make();
        var item = (await ops.DetectAsync("uk", "StatusMismatch", "p1", "d", default)).Item;
        var stale = item.Assign("ana", "ana", DateTimeOffset.UnixEpoch).Value;
        (await ops.AssignAsync("uk", item.Id, "bob", "bob", default)).IsSuccess.ShouldBeTrue();

        (await store.TryReplaceAsync(stale, item.Version, default)).ShouldBeFalse();
        (await store.GetAsync("uk", item.Id, default))!.Owner.ShouldBe("bob");
    }

    [Fact]
    public async Task Another_tenants_item_reads_as_missing_and_cannot_be_changed()
    {
        var (ops, _, store) = Make();
        var item = (await ops.DetectAsync("uk", "StatusMismatch", "p1", "d", default)).Item;

        (await store.GetAsync("us", item.Id, default)).ShouldBeNull();
        (await ops.AssignAsync("us", item.Id, "eve", "eve", default)).Error.ShouldBe(OpsErrors.NotFound);
        (await ops.ResolveAsync("us", item.Id, "closed by another tenant", "eve", default)).Error.ShouldBe(OpsErrors.NotFound);
        (await store.GetAsync("uk", item.Id, default))!.Status.ShouldBe(OpsStatus.Open);
    }

    [Fact]
    public async Task An_unknown_item_is_not_found()
    {
        var (ops, _, _) = Make();

        (await ops.AssignAsync("uk", Guid.NewGuid(), "ana", "ana", default)).Error.ShouldBe(OpsErrors.NotFound);
    }

    [Fact]
    public async Task The_summary_counts_open_overdue_and_closed_in_time()
    {
        var (ops, time, _) = Make();
        var a = (await ops.DetectAsync("uk", "StatusMismatch", "a", "d", default)).Item.Id;
        await ops.DetectAsync("uk", "StatusMismatch", "b", "d", default);
        await ops.DetectAsync("uk", "UnknownAtLedger", "c", "d", default);
        await ops.AssignAsync("uk", a, "ana", "ana", default);
        await ops.ResolveAsync("uk", a, "ok", "ana", default);
        time.Advance(TimeSpan.FromHours(5));

        var summary = await ops.SummaryAsync("uk", default);

        summary.ShouldBe(new OpsSummary(Open: 2, InProgress: 0, Overdue: 1, Resolved: 1, ResolvedInTime: 1));
    }

    [Fact]
    public async Task Another_tenants_items_are_never_counted()
    {
        var (ops, _, _) = Make();
        await ops.DetectAsync("uk", "StatusMismatch", "a", "d", default);
        await ops.DetectAsync("us", "StatusMismatch", "a", "d", default);

        (await ops.SummaryAsync("uk", default)).Open.ShouldBe(1);
    }
}

public class ReconciliationServiceTests
{
    private static RequestPayoutCommand Request(Guid customer, long amount) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, "GB29NWBK60161331926819", Guid.NewGuid().ToString());

    private static Task<ReconciliationReport> Run(Harness h) =>
        h.Sp.GetRequiredService<ReconciliationService>().RunAsync(Harness.Tenant, Harness.Ccy, default);

    private static Task<IReadOnlyList<OpsItem>> Items(Harness h) =>
        h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default);

    private static async Task<Guid> SettledEverywhere(Harness h, long amount)
    {
        var customer = Guid.NewGuid();
        await h.Fund(customer, amount * 2);
        h.Bank.Mode = BankMode.SettleNow;
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, amount))).Value;
        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", amount, Harness.Ccy, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        return id;
    }

    [Fact]
    public async Task When_the_book_and_the_bank_agree_nothing_is_opened()
    {
        var h = new Harness();
        await SettledEverywhere(h, 200_00);

        var report = await Run(h);

        report.Divergences.ShouldBeEmpty();
        (report.BankLines, report.BookLines).ShouldBe((1, 1));
        (await Items(h)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_settlement_the_bank_made_and_the_webhook_never_told_us_is_found_and_then_heals()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;
        h.Bank.SettleSilently(id.ToString("N"));

        var first = await Run(h);

        first.Divergences.ShouldHaveSingleItem().Kind.ShouldBe(DivergenceKind.StatusMismatch);
        first.Opened.ShouldBe(1);
        var item = (await Items(h)).ShouldHaveSingleItem();
        item.Subject.ShouldBe(id.ToString("N"));
        item.Status.ShouldBe(OpsStatus.Open);
        item.DueAt.ShouldBe(h.Time.GetUtcNow().AddHours(4));

        (await Run(h)).Opened.ShouldBe(0);
        (await Items(h)).Count.ShouldBe(1);

        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", 200_00, Harness.Ccy, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        var healed = await Run(h);

        healed.Divergences.ShouldBeEmpty();
        healed.AutoResolved.ShouldBe(1);
        (await Items(h)).ShouldHaveSingleItem().Status.ShouldBe(OpsStatus.Resolved);
    }

    [Fact]
    public async Task A_transfer_nobody_asked_for_opens_an_unknown_item_with_the_longer_deadline()
    {
        var h = new Harness();
        h.Bank.Extra.Add(new BankStatementLine(Guid.NewGuid().ToString("N"), "tr_x", 77_00, Harness.Ccy, DateTimeOffset.UnixEpoch));

        var report = await Run(h);

        report.Divergences.ShouldHaveSingleItem().Kind.ShouldBe(DivergenceKind.UnknownAtLedger);
        (await Items(h)).ShouldHaveSingleItem().DueAt.ShouldBe(h.Time.GetUtcNow().AddHours(8));
    }

    [Fact]
    public async Task A_payout_we_settled_that_the_bank_forgot_is_missing_at_the_bank()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 150_00);
        h.Bank.Hidden.Add(id.ToString("N"));

        var report = await Run(h);

        report.Divergences.ShouldHaveSingleItem().Kind.ShouldBe(DivergenceKind.MissingAtBank);
    }

    [Fact]
    public async Task A_different_amount_on_each_side_is_an_amount_mismatch()
    {
        var h = new Harness();
        var id = await SettledEverywhere(h, 150_00);
        h.Bank.Hidden.Add(id.ToString("N"));
        h.Bank.Extra.Add(new BankStatementLine(id.ToString("N"), "tr_1", 149_00, Harness.Ccy, DateTimeOffset.UnixEpoch));

        (await Run(h)).Divergences.ShouldHaveSingleItem().Kind.ShouldBe(DivergenceKind.AmountMismatch);
    }

    [Fact]
    public async Task Another_currency_on_the_statement_is_not_compared()
    {
        var h = new Harness();
        h.Bank.Extra.Add(new BankStatementLine(Guid.NewGuid().ToString("N"), "tr_usd", 10_00, "USD", DateTimeOffset.UnixEpoch));

        (await Run(h)).Divergences.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_transfer_for_another_tenants_payout_is_unknown_here()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 100_00))).Value;
        h.Bank.Extra.Add(new BankStatementLine(id.ToString("N"), "tr_1", 100_00, Harness.Ccy, DateTimeOffset.UnixEpoch));

        var report = await h.Sp.GetRequiredService<ReconciliationService>().RunAsync("us", Harness.Ccy, default);

        report.Divergences.ShouldHaveSingleItem().Kind.ShouldBe(DivergenceKind.UnknownAtLedger);
    }

    [Fact]
    public async Task A_bank_that_cannot_be_reached_compares_nothing_and_opens_nothing()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.Unavailable;

        await Should.ThrowAsync<BankUnavailableException>(() => Run(h));

        (await Items(h)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Reconciling_never_moves_money()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        h.Bank.Extra.Add(new BankStatementLine(Guid.NewGuid().ToString("N"), "tr_x", 77_00, Harness.Ccy, DateTimeOffset.UnixEpoch));
        var before = await h.Journals.BalancesAsync(Harness.Tenant, default);

        await Run(h);
        await Run(h);

        (await h.Journals.BalancesAsync(Harness.Tenant, default)).ShouldBe(before);
        (await h.Balanced()).ShouldBeTrue();
    }
}

public class DeadLetterOpsHandlerTests
{
    private static (DeadLetterOpsHandler Handler, IOpsStore Store) Make()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTime(new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero)));
        services.AddSingleton<IOpsStore, Lab.Ledger.Infrastructure.InMemoryOpsStore>();
        services.AddScoped<OpsService>();
        var sp = services.BuildServiceProvider();
        return (new DeadLetterOpsHandler(sp.GetRequiredService<IServiceScopeFactory>(), new DeadLetterWatch("uk")), sp.GetRequiredService<IOpsStore>());
    }

    private static ConsumedMessage Poison(Guid id, string payload = "{\"email\":\"ana@example.com\"}") =>
        new(id, "OrderPlaced", "k", payload, "orders.events.dlq", "corr-1");

    [Fact]
    public async Task A_dead_letter_becomes_an_item_with_a_day_to_deal_with_it()
    {
        var (handler, store) = Make();
        var id = Guid.NewGuid();

        await handler.HandleAsync(Poison(id), default);

        var item = (await store.ListAsync("uk", null, default)).ShouldHaveSingleItem();
        item.Kind.ShouldBe(OpsItem.DeadLetterKind);
        item.Subject.ShouldBe(id.ToString("N"));
        item.DueAt.ShouldBe(item.OpenedAt.AddHours(24));
        item.Detail.ShouldContain("orders.events");
        item.Detail.ShouldContain("OrderPlaced");
        item.Detail.ShouldContain("corr-1");
    }

    [Fact]
    public async Task The_item_never_carries_the_message_payload()
    {
        var (handler, store) = Make();

        await handler.HandleAsync(Poison(Guid.NewGuid()), default);

        var item = (await store.ListAsync("uk", null, default)).Single();
        item.Detail.ShouldNotContain("ana@example.com");
        item.History.ShouldAllBe(h => h.Note == null || !h.Note.Contains("ana@example.com"));
    }

    [Fact]
    public async Task Receiving_the_same_dead_letter_twice_opens_one_item()
    {
        var (handler, store) = Make();
        var id = Guid.NewGuid();

        await handler.HandleAsync(Poison(id), default);
        await handler.HandleAsync(Poison(id), default);

        (await store.ListAsync("uk", null, default)).Count.ShouldBe(1);
    }
}
