using Lab.Application;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// The internal reconciliation against EventStoreDB and Postgres. Each case runs in a tenant of its own, so the whole tenant is the case and
/// "exactly one divergence" means exactly one, even though every other test of the suite writes to the same stores. A process dies at the named
/// fault point between the journal and the event; a later process, past the grace period, adopts the journal once and a second run finds
/// nothing. A corpus of events written by hand with no journal behind them becomes ops items, and no run ever writes a journal for them.
/// </summary>
public sealed class InternalReconciliationTests
{
    private const string Postgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const string Ccy = "GBP";
    private static readonly TimeSpan PastGrace = InternalReconciliationOptions.Default.Grace + TimeSpan.FromSeconds(5);
    private readonly string _tenant = "rc" + Guid.NewGuid().ToString("N")[..10];

    private sealed class CrashAt(LedgerFaultPoint at) : IFaultPoint
    {
        private int _visits;

        public ValueTask ReachAsync(LedgerFaultPoint point, Guid aggregateId, CancellationToken ct) =>
            point == at && Interlocked.Increment(ref _visits) == 1
                ? throw new InvalidOperationException($"the process died at {point}")
                : ValueTask.CompletedTask;
    }

    private sealed class Clock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + ahead;
    }

    /// <summary>A Ledger host of its own, with its own clock, that only knows the case's tenant. No worker runs, so only the test moves anything.</summary>
    private WebApplicationFactory<Program> Start(TimeSpan ahead = default, IFaultPoint? fault = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", new string('f', 48))
                .UseSetting("EventStore:Provider", "EventStoreDb")
                .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
                .UseSetting("Postgres:ConnectionString", Postgres)
                .UseSetting($"Tenants:{_tenant}:Settings:Currency", Ccy)
                .UseSetting($"Tenants:{_tenant}:Settings:AllowedCurrencies:0", Ccy)
                .UseSetting("Holds:ExpiryWorker", "false")
                .UseSetting("Ledger:Idempotency:Sweeper", "false");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<TimeProvider>(new Clock(ahead));
                if (fault is not null)
                {
                    s.AddSingleton(fault);
                }
            });
        });

    private static async Task<Result<TResult>> SendAsync<TCommand, TResult>(IServiceProvider services, TCommand command) where TCommand : ICommand<TResult>
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    private async Task<InternalReconciliationReport> ReconcileAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<InternalReconciliationService>().RunAsync([_tenant], default)).Single();
    }

    private async Task<List<OpsItem>> OpsAsync(IServiceProvider services) =>
        [.. (await services.GetRequiredService<IOpsStore>().ListAsync(_tenant, null, default)).Where(i => InternalReconciliationService.OpsKinds.Contains(i.Kind))];

    private static async Task<List<IDomainEvent>> StreamAsync(IServiceProvider services, string category, Guid id) =>
        [.. (await services.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(category, id), 0, default)).Select(e => e.Data)];

    private async Task<long> CountAsync(IServiceProvider services, string reference)
    {
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "SELECT count(*) FROM ledger_journals WHERE tenant_id = @t AND reference = @r");
        command.Parameters.AddWithValue("t", _tenant);
        command.Parameters.AddWithValue("r", reference);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<Guid> AuthorizedAsync(IServiceProvider services, Guid customer, long amount)
    {
        (await SendAsync<FundWalletCommand, Unit>(services, new(_tenant, customer, Ccy, 100_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        var authorized = await SendAsync<AuthorizeCardCommand, Guid>(services, new(_tenant, customer, Ccy, amount, "rc" + Guid.NewGuid().ToString("N")[..8], Guid.NewGuid().ToString()));
        authorized.IsSuccess.ShouldBeTrue(authorized.IsFailure ? authorized.Error.Code : null);
        return authorized.Value;
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task A_capture_killed_between_its_journal_and_its_event_leaves_one_orphan_that_is_adopted_once()
    {
        using var metrics = new MetricRecorder();
        await using var first = Start();
        var payment = await AuthorizedAsync(first.Services, Guid.NewGuid(), 40_00);

        await using (var dying = Start(fault: new CrashAt(LedgerFaultPoint.AfterJournalPost)))
        {
            await Should.ThrowAsync<InvalidOperationException>(() =>
                SendAsync<CaptureCardCommand, Unit>(dying.Services, new(payment, 25_00, Guid.NewGuid().ToString())));
        }

        var close = Books.CardCloseReference(payment);
        (await CountAsync(first.Services, close)).ShouldBe(1L);
        (await StreamAsync(first.Services, LedgerServices.CardCategory, payment)).OfType<CardCaptured>().ShouldBeEmpty();

        var early = await ReconcileAsync(first.Services);
        var waiting = early.Findings.ShouldHaveSingleItem();
        (waiting.Divergence.Kind, waiting.Divergence.Reference, waiting.Action).ShouldBe((InternalDivergenceKind.JournalWithoutEvent, close, InternalAction.InGrace));
        (await StreamAsync(first.Services, LedgerServices.CardCategory, payment)).OfType<CardCaptured>().ShouldBeEmpty();

        await using var later = Start(PastGrace);
        var adopting = await ReconcileAsync(later.Services);
        var adopted = adopting.Findings.ShouldHaveSingleItem();
        (adopted.Divergence.Kind, adopted.Divergence.Reference, adopted.Action).ShouldBe((InternalDivergenceKind.JournalWithoutEvent, close, InternalAction.Adopted));
        adopting.Aggregates.ShouldBe(1);
        (adopting.Adopted, adopting.Opened).ShouldBe((1, 0));
        (await StreamAsync(later.Services, LedgerServices.CardCategory, payment)).OfType<CardCaptured>().ShouldHaveSingleItem().CapturedAmount.ShouldBe(25_00);

        var again = await ReconcileAsync(later.Services);
        again.Findings.ShouldBeEmpty();
        (again.Adopted, again.Opened, again.Converged).ShouldBe((0, 0, 0));
        (await StreamAsync(later.Services, LedgerServices.CardCategory, payment)).OfType<CardCaptured>().ShouldHaveSingleItem();
        (await CountAsync(later.Services, close)).ShouldBe(1L);
        (await OpsAsync(later.Services)).ShouldBeEmpty();
        metrics.Of("lab.ledger.internal_divergences", "tenant", _tenant).Select(s => ((string)s.Tags["kind"]!, (string)s.Tags["action"]!)).ShouldBe(
            [("JournalWithoutEvent", "InGrace"), ("JournalWithoutEvent", "Adopted")]);
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task A_hand_made_corpus_of_events_without_journals_becomes_ops_items_and_is_never_corrected()
    {
        using var metrics = new MetricRecorder();
        await using var writer = Start();
        await using var scope = writer.Services.CreateAsyncScope();
        var payments = scope.ServiceProvider.GetRequiredService<IAggregateRepository<CardPayment, Guid>>();
        var customer = Guid.NewGuid();
        var orphan = CardPayment.Authorize(Guid.NewGuid(), customer, _tenant, Ccy, 30_00, "ghost", DateTimeOffset.UtcNow).Value;
        await payments.SaveAsync(orphan, EventMetadata.Empty, default);

        var settled = await AuthorizedAsync(writer.Services, customer, 40_00);
        (await SendAsync<CaptureCardCommand, Unit>(writer.Services, new(settled, 25_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        var payment = (await payments.LoadAsync(settled, default))!;
        payment.Settle(DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        await payments.SaveAsync(payment, EventMetadata.Empty, default);

        string[] missing = [Books.CardAuthorizeReference(orphan.Id), Books.CardSettleReference(settled)];
        await using var later = Start(PastGrace);
        var first = await ReconcileAsync(later.Services);

        first.Findings.Select(f => (f.Divergence.Kind, f.Divergence.Reference, f.Action)).ShouldBe(
            missing.Select(r => (InternalDivergenceKind.EventWithoutJournal, r, InternalAction.OpsItem)), ignoreOrder: true);
        (first.Adopted, first.Opened).ShouldBe((0, 2));

        await using var muchLater = Start(TimeSpan.FromDays(30));
        var second = await ReconcileAsync(muchLater.Services);

        second.Findings.Count.ShouldBe(2);
        second.Findings.ShouldAllBe(f => f.Action == InternalAction.OpsItem);
        (second.Adopted, second.Opened).ShouldBe((0, 0));
        foreach (var reference in missing)
        {
            (await CountAsync(muchLater.Services, reference)).ShouldBe(0L);
        }

        (await StreamAsync(muchLater.Services, LedgerServices.CardCategory, orphan.Id)).Count.ShouldBe(1);
        (await StreamAsync(muchLater.Services, LedgerServices.CardCategory, settled)).Count.ShouldBe(3);
        var items = await OpsAsync(muchLater.Services);
        items.Select(i => (i.Kind, i.Subject, i.Status)).ShouldBe(missing.Select(r => ("ledger.event_without_journal", r, OpsStatus.Open)), ignoreOrder: true);
        metrics.Sum("lab.ledger.internal_divergences", "tenant", _tenant).ShouldBe(4);
        metrics.Of("lab.ledger.internal_divergences", "tenant", _tenant).ShouldAllBe(s => (string)s.Tags["kind"]! == "EventWithoutJournal" && (string)s.Tags["action"]! == "OpsItem");
    }
}
