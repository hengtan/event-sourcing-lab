using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.Tests;

/// <summary>
/// The internal reconciliation between the book and the streams, in memory: every kind of divergence it names, the grace period that keeps
/// it off a command that is still running, the adoption it does on its own and the ops item it opens for everything else.
/// </summary>
public class InternalReconciliationTests
{
    private static readonly TimeSpan PastGrace = InternalReconciliationOptions.Default.Grace + TimeSpan.FromSeconds(1);

    private sealed class CrashAt(LedgerFaultPoint at, int skip = 0) : IFaultPoint
    {
        private int _visits;

        public ValueTask ReachAsync(LedgerFaultPoint point, Guid aggregateId, CancellationToken ct) =>
            point == at && Interlocked.Increment(ref _visits) == skip + 1
                ? throw new InvalidOperationException($"the process died at {point}")
                : ValueTask.CompletedTask;
    }

    private static async Task<InternalReconciliationReport> RunAsync(Harness h)
    {
        await using var scope = h.Sp.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<InternalReconciliationService>().RunAsync([Harness.Tenant], default)).Single();
    }

    private static async Task<List<OpsItem>> OpsAsync(Harness h) =>
        [.. (await h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default)).Where(i => InternalReconciliationService.OpsKinds.Contains(i.Kind))];

    private static async Task<List<IDomainEvent>> StreamAsync(Harness h, string category, Guid id) =>
        [.. (await h.Sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(category, id), 0, default)).Select(e => e.Data)];

    private static async Task<Guid> AuthorizedAsync(Harness h, Guid customer)
    {
        await h.Fund(customer, 100_00);
        return (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee", Guid.NewGuid().ToString()))).Value;
    }

    private static Task SaveAsync<T>(Harness h, T aggregate) where T : AggregateRoot<Guid> =>
        h.Sp.GetRequiredService<IAggregateRepository<T, Guid>>().SaveAsync(aggregate, EventMetadata.Empty, default);

    [Fact]
    public void The_reconciler_names_each_kind_of_divergence()
    {
        JournalClaim[] stream =
        [
            new("card:a:authorize", "authorize", 40_00),
            new("card:a:close", "capture", 25_00),
            new("card:b:close", "capture", 25_00),
            new("card:c:settle", "settle", 25_00),
        ];
        JournalClaim[] book =
        [
            new("card:a:authorize", "authorize", 40_00, Harness.Start),
            new("card:a:close", "capture", 20_00, Harness.Start),
            new("card:b:close", "reverse", 40_00, Harness.Start),
            new("card:d:close", "capture", 10_00, Harness.Start),
        ];

        var found = InternalReconciler.Compare(stream, book).Select(d => (d.Kind, d.Reference)).ToList();

        found.ShouldBe(
        [
            (InternalDivergenceKind.AmountMismatch, "card:a:close"),
            (InternalDivergenceKind.StateMismatch, "card:b:close"),
            (InternalDivergenceKind.JournalWithoutEvent, "card:d:close"),
            (InternalDivergenceKind.EventWithoutJournal, "card:c:settle"),
        ], ignoreOrder: true);
    }

    [Fact]
    public void A_legacy_reference_reconciles_against_the_step_that_replaced_it_and_a_second_close_is_an_orphan()
    {
        JournalClaim[] stream = [new("card:a:close", "capture", 25_00)];
        JournalClaim[] book =
        [
            new("card:a:close", "capture", 25_00, Harness.Start, "card:a:capture"),
            new("card:a:close", "reverse", 40_00, Harness.Start.AddSeconds(1), "card:a:reverse"),
        ];

        var found = InternalReconciler.Compare(stream, book).ShouldHaveSingleItem();

        (found.Kind, found.Reference).ShouldBe((InternalDivergenceKind.JournalWithoutEvent, "card:a:reverse"));
    }

    [Fact]
    public async Task Every_product_driven_to_its_end_reconciles_clean()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.SettleNow;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 10_000_00);

        var captured = (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee", "a1"))).Value;
        (await h.Send<CaptureCardCommand, Unit>(new(captured, 25_00, "c1"))).IsSuccess.ShouldBeTrue();
        (await h.Send<SettleCardCommand, Unit>(new(captured, "s1"))).IsSuccess.ShouldBeTrue();
        var refunded = (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 30_00, "books", "a2"))).Value;
        (await h.Send<CaptureCardCommand, Unit>(new(refunded, 30_00, "c2"))).IsSuccess.ShouldBeTrue();
        (await h.Send<RefundCardCommand, Unit>(new(refunded, "r2"))).IsSuccess.ShouldBeTrue();
        var reversed = (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 10_00, "fuel", "a3"))).Value;
        (await h.Send<ReverseCardCommand, Unit>(new(reversed, "v3"))).IsSuccess.ShouldBeTrue();

        var hold = (await h.Send<PlaceFundHoldCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 50_00, "hotel", 600, "h1"))).Value;
        (await h.Send<CaptureFundHoldCommand, Unit>(new(hold, 20_00, "hc1"))).IsSuccess.ShouldBeTrue();
        var released = (await h.Send<PlaceFundHoldCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 15_00, "hotel", 600, "h2"))).Value;
        (await h.Send<ReleaseFundHoldCommand, Unit>(new(released, "hr2"))).IsSuccess.ShouldBeTrue();

        var deposit = (await h.Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 1_000_00, 30, 250, "acme", "d1"))).Value;
        (await h.Send<RedeemDepositCommand, Unit>(new(deposit, "dr1"))).IsSuccess.ShouldBeTrue();
        (await h.Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 500_00, 30, 0, "acme", "d2"))).IsSuccess.ShouldBeTrue();

        (await h.Send<RequestPayoutCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 70_00, "GB29NWBK60161331926819", "p1"))).IsSuccess.ShouldBeTrue();
        h.Bank.Mode = BankMode.Reject;
        (await h.Send<RequestPayoutCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 60_00, "GB29NWBK60161331926819", "p2"))).IsSuccess.ShouldBeTrue();
        h.Time.Advance(PastGrace);

        var report = await RunAsync(h);

        report.Findings.ShouldBeEmpty(string.Join("; ", report.Findings.Select(f => $"{f.Divergence.Kind} {f.Divergence.Reference}")));
        report.Aggregates.ShouldBe(9);
        report.Journals.ShouldBeGreaterThan(0);
        (await OpsAsync(h)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_capture_that_died_after_its_journal_is_left_alone_in_the_grace_period_then_adopted_once()
    {
        var h = new Harness();
        var id = await AuthorizedAsync(h, Guid.NewGuid());
        var dying = h.Restart(new CrashAt(LedgerFaultPoint.AfterJournalPost));
        await Should.ThrowAsync<InvalidOperationException>(() => dying.Send<CaptureCardCommand, Unit>(new(id, 25_00, "k")));
        (await StreamAsync(h, LedgerServices.CardCategory, id)).OfType<CardCaptured>().ShouldBeEmpty();

        var early = await RunAsync(h);
        var waiting = early.Findings.ShouldHaveSingleItem();
        (waiting.Divergence.Kind, waiting.Divergence.Reference, waiting.Action)
            .ShouldBe((InternalDivergenceKind.JournalWithoutEvent, Books.CardCloseReference(id), InternalAction.InGrace));
        (await StreamAsync(h, LedgerServices.CardCategory, id)).OfType<CardCaptured>().ShouldBeEmpty();
        (await OpsAsync(h)).ShouldBeEmpty();

        h.Time.Advance(PastGrace);
        var first = await RunAsync(h);
        var adopted = first.Findings.ShouldHaveSingleItem();
        (adopted.Divergence.Kind, adopted.Action).ShouldBe((InternalDivergenceKind.JournalWithoutEvent, InternalAction.Adopted));
        first.Adopted.ShouldBe(1);
        first.Opened.ShouldBe(0);
        (await StreamAsync(h, LedgerServices.CardCategory, id)).OfType<CardCaptured>().ShouldHaveSingleItem().CapturedAmount.ShouldBe(25_00);

        var second = await RunAsync(h);
        second.Findings.ShouldBeEmpty();
        second.Adopted.ShouldBe(0);
        (await StreamAsync(h, LedgerServices.CardCategory, id)).OfType<CardCaptured>().ShouldHaveSingleItem();
        (await OpsAsync(h)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_fund_hold_capture_and_a_deposit_reward_that_died_after_their_journals_are_adopted_with_the_existing_rules()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 2_000_00);
        var hold = (await h.Send<PlaceFundHoldCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "hotel", 600, "h"))).Value;
        await Should.ThrowAsync<InvalidOperationException>(() =>
            h.Restart(new CrashAt(LedgerFaultPoint.AfterJournalPost)).Send<CaptureFundHoldCommand, Unit>(new(hold, 30_00, "hc")));
        var depositKey = "deposit";
        await Should.ThrowAsync<InvalidOperationException>(() => h.Restart(new CrashAt(LedgerFaultPoint.AfterJournalPost, skip: 1))
            .Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 1_000_00, 30, 250, "acme", depositKey)));
        var deposit = DerivedId.For("term-deposit", Harness.Tenant, depositKey);
        h.Time.Advance(PastGrace);

        var report = await RunAsync(h);

        report.Findings.Select(f => (f.Divergence.Kind, f.Divergence.Reference, f.Action)).ShouldBe(
        [
            (InternalDivergenceKind.JournalWithoutEvent, Books.CloseReference(hold), InternalAction.Adopted),
            (InternalDivergenceKind.JournalWithoutEvent, Books.DepositOutcomeReference(deposit), InternalAction.Adopted),
        ], ignoreOrder: true);
        (await StreamAsync(h, LedgerServices.FundHoldCategory, hold)).OfType<FundHoldCaptured>().ShouldHaveSingleItem().CapturedAmount.ShouldBe(30_00);
        (await StreamAsync(h, LedgerServices.DepositCategory, deposit)).OfType<TermDepositActivated>().ShouldHaveSingleItem();
        (await RunAsync(h)).Findings.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_event_without_a_journal_becomes_an_ops_item_and_is_never_fixed()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var payment = CardPayment.Authorize(Guid.NewGuid(), customer, Harness.Tenant, Harness.Ccy, 40_00, "ghost", h.Time.GetUtcNow()).Value;
        await SaveAsync(h, payment);
        h.Time.Advance(PastGrace);

        var first = await RunAsync(h);
        h.Time.Advance(TimeSpan.FromDays(30));
        var second = await RunAsync(h);

        var finding = first.Findings.ShouldHaveSingleItem();
        (finding.Divergence.Kind, finding.Divergence.Reference, finding.Action)
            .ShouldBe((InternalDivergenceKind.EventWithoutJournal, Books.CardAuthorizeReference(payment.Id), InternalAction.OpsItem));
        first.Opened.ShouldBe(1);
        second.Findings.ShouldHaveSingleItem().Action.ShouldBe(InternalAction.OpsItem);
        second.Opened.ShouldBe(0);
        second.Adopted.ShouldBe(0);
        var item = (await OpsAsync(h)).ShouldHaveSingleItem();
        (item.Kind, item.Subject, item.Status).ShouldBe(("ledger.event_without_journal", Books.CardAuthorizeReference(payment.Id), OpsStatus.Open));
        (await h.Journals.ByReferenceAsync(Harness.Tenant, Books.CardAuthorizeReference(payment.Id), default)).ShouldBeNull();
        (await StreamAsync(h, LedgerServices.CardCategory, payment.Id)).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(20_00, InternalDivergenceKind.AmountMismatch)]
    [InlineData(0, InternalDivergenceKind.StateMismatch)]
    public async Task A_close_the_book_and_the_stream_disagree_on_is_an_ops_item_and_neither_side_changes(long bookCaptured, InternalDivergenceKind kind)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var now = h.Time.GetUtcNow();
        var payment = CardPayment.Authorize(Guid.NewGuid(), customer, Harness.Tenant, Harness.Ccy, 40_00, "split", now).Value;
        (await h.Journals.PostAsync(Books.Hold(payment, now).Value, default)).IsSuccess.ShouldBeTrue();
        var close = bookCaptured > 0 ? Books.Capture(payment, bookCaptured, 0, now).Value : Books.Release(payment, now).Value;
        (await h.Journals.PostAsync(close, default)).IsSuccess.ShouldBeTrue();
        payment.Capture(25_00, now).IsSuccess.ShouldBeTrue();
        await SaveAsync(h, payment);
        h.Time.Advance(PastGrace);

        var report = await RunAsync(h);
        var again = await RunAsync(h);

        var finding = report.Findings.ShouldHaveSingleItem();
        (finding.Divergence.Kind, finding.Divergence.Reference, finding.Action).ShouldBe((kind, Books.CardCloseReference(payment.Id), InternalAction.OpsItem));
        again.Opened.ShouldBe(0);
        (await OpsAsync(h)).ShouldHaveSingleItem().Kind.ShouldBe(InternalReconciliationService.OpsKind(kind));
        (await StreamAsync(h, LedgerServices.CardCategory, payment.Id)).Count.ShouldBe(2);
        JournalRules.SameLines((await h.Journals.ByReferenceAsync(Harness.Tenant, close.Reference, default))!, close).ShouldBeTrue();
    }

    [Fact]
    public async Task A_journal_with_no_stream_is_an_ops_item_and_the_item_closes_itself_once_nothing_diverges()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = DerivedId.For("card-payment", Harness.Tenant, "lost");
        var authorize = await Should.ThrowAsync<InvalidOperationException>(() => h.Restart(new CrashAt(LedgerFaultPoint.AfterJournalPost))
            .Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee", "lost")));
        authorize.ShouldNotBeNull();
        h.Time.Advance(PastGrace);

        var report = await RunAsync(h);
        var finding = report.Findings.ShouldHaveSingleItem();
        (finding.Divergence.Kind, finding.Divergence.Reference, finding.Action)
            .ShouldBe((InternalDivergenceKind.JournalWithoutEvent, Books.CardAuthorizeReference(id), InternalAction.OpsItem));

        (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee", "lost"))).IsSuccess.ShouldBeTrue();
        var healed = await RunAsync(h);

        healed.Findings.ShouldBeEmpty();
        healed.Converged.ShouldBe(1);
        (await OpsAsync(h)).ShouldHaveSingleItem().Status.ShouldBe(OpsStatus.Resolved);
    }

    [Fact]
    public void The_job_is_off_unless_an_interval_is_configured_and_the_grace_period_defaults_to_five_minutes()
    {
        var unset = InternalReconciliationSettings.Read(new ConfigurationBuilder().Build());
        var set = InternalReconciliationSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ledger:InternalReconciliation:IntervalSeconds"] = "900",
            ["Ledger:InternalReconciliation:GraceSeconds"] = "60",
        }).Build());

        (unset.Interval, unset.Grace).ShouldBe((TimeSpan.Zero, TimeSpan.FromMinutes(5)));
        (set.Interval, set.Grace).ShouldBe((TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task The_scheduled_job_runs_the_reconciliation_on_its_interval_and_opens_the_ops_item()
    {
        var h = new Harness();
        var payment = CardPayment.Authorize(Guid.NewGuid(), Guid.NewGuid(), Harness.Tenant, Harness.Ccy, 40_00, "ghost", h.Time.GetUtcNow()).Value;
        await SaveAsync(h, payment);
        h.Time.Advance(PastGrace);
        using var worker = new InternalReconciliationWorker(
            h.Sp.GetRequiredService<IServiceScopeFactory>(), InternalReconciliationOptions.Default with { Interval = TimeSpan.FromMilliseconds(20) },
            Lab.Tenancy.TenantCatalog.Demo(), NullLogger<InternalReconciliationWorker>.Instance);

        await worker.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await OpsAsync(h)).Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await worker.StopAsync(default);
        var item = (await OpsAsync(h)).ShouldHaveSingleItem();
        (item.Kind, item.Subject).ShouldBe(("ledger.event_without_journal", Books.CardAuthorizeReference(payment.Id)));
    }
}
