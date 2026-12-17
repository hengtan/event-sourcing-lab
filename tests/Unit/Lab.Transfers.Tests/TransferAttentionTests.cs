using System.Text.Json;
using Lab.InMemory;
using Lab.Sagas;
using Lab.SharedKernel;
using Lab.Transfers.Application;

namespace Lab.Transfers.Tests;

public class TransferAttentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private enum Credits { Land, NoAnswer, Refused }

    /// <summary>Debits land. Credits land, get no answer (the outcome is unknown) or are refused, the refund included.</summary>
    private sealed class BrokenCredits(Credits credits) : IAccountsGateway
    {
        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
            Task.FromResult(Result.Success());

        public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
            credits switch
            {
                Credits.NoAnswer => throw new HttpRequestException("Accounts answered 503."),
                Credits.Refused => Task.FromResult<Result>(Error.BusinessRule("account.closed", "The account is closed.")),
                _ => Task.FromResult(Result.Success()),
            };
    }

    /// <summary>
    /// A ledger that keeps balances and applies each reference once, as Accounts does. While <see cref="Lossy"/> names a call, that call applies
    /// its effect and then the answer is lost on the way back, so the saga cannot tell whether the money moved.
    /// </summary>
    private sealed class LossyLedger : IAccountsGateway
    {
        private readonly HashSet<string> _applied = [];

        public Dictionary<Guid, decimal> Balances { get; } = [];

        public string? Lossy { get; set; }

        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
            Apply(accountId, -amount, reference, "debit");

        public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
            Apply(accountId, amount, reference, reference.EndsWith(":refund", StringComparison.Ordinal) ? "refund" : "credit");

        private Task<Result> Apply(Guid accountId, decimal amount, string reference, string kind)
        {
            if (_applied.Add(reference))
            {
                Balances[accountId] = Balances.GetValueOrDefault(accountId) + amount;
            }

            return Lossy == kind ? throw new HttpRequestException("Accounts did not answer in time.") : Task.FromResult(Result.Success());
        }
    }

    private sealed class Notifier(bool fails) : ITransferNotifier
    {
        public Task<Result> NotifyAsync(TransferContext transfer, string reference, CancellationToken ct) =>
            Task.FromResult(fails ? Result.Failure(Error.Failure("mail.down", "smtp down")) : Result.Success());
    }

    private static SagaDefinition<TransferContext> Definition() => TransferSaga.Define(new BrokenCredits(Credits.Land), new Notifier(false));

    private static async Task<(SagaInstance Saga, SagaDefinition<TransferContext> Definition)> ParkAsync(
        TransferContext context, Credits credits = Credits.NoAnswer, bool notifyFails = false)
    {
        var definition = TransferSaga.Define(new BrokenCredits(credits), new Notifier(notifyFails));
        var orchestrator = new SagaOrchestrator<TransferContext>(definition, new InMemorySagaStateStore(), SagaRetryPolicy.Immediate(2), TimeProvider.System);
        return (await orchestrator.RunAsync(context.TransferId, context, CancellationToken.None), definition);
    }

    private static TransferContext Transfer(decimal amount, string? currency, string tenant = "acme") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), amount, tenant, "alice", currency);

    private static SagaInstance Saga(TransferContext context, SagaStatus status, int nextStep, int cursor, DateTimeOffset startedAt) =>
        new(context.TransferId, TransferSaga.Name, status, nextStep, cursor, JsonSerializer.Serialize(context), 3, null, [], startedAt, null, startedAt);

    [Fact]
    public async Task A_transfer_whose_credit_never_answers_parks_on_the_credit_with_the_exact_amount_at_risk_in_minor_units()
    {
        var (saga, definition) = await ParkAsync(Transfer(123.45m, "BRL", tenant: "ACME"));

        var parked = ParkedTransfer.Describe(definition, saga);

        saga.Status.ShouldBe(SagaStatus.NeedsAttention);
        saga.History.ShouldBe(["debit-source:done", "credit-destination:outcome_unknown"]);
        parked.ShouldNotBeNull();
        parked.Step.ShouldBe("credit-destination");
        parked.Compensating.ShouldBeFalse();
        parked.MoneyAtRisk.ShouldBeTrue();
        parked.AmountAtRiskMinor.ShouldBe(12345);
        parked.Currency.ShouldBe("BRL");
        parked.TenantId.ShouldBe("acme");
        parked.Reason.ShouldBe("Accounts answered 503.");
        parked.Detail.ShouldBe("credit-destination ran out of retries with its outcome unknown: Accounts answered 503. Money at risk: 12345 minor units of BRL.");
    }

    [Fact]
    public async Task A_transfer_whose_refund_is_refused_parks_its_compensation_with_the_amount_at_risk()
    {
        var (saga, definition) = await ParkAsync(Transfer(80m, "BRL"), Credits.Refused);

        var parked = ParkedTransfer.Describe(definition, saga)!;

        saga.History.ShouldBe(["debit-source:done", "credit-destination:failed", "debit-source:compensation_exhausted"]);
        parked.Step.ShouldBe("debit-source");
        parked.Compensating.ShouldBeTrue();
        parked.MoneyAtRisk.ShouldBeTrue();
        parked.AmountAtRiskMinor.ShouldBe(8000);
        parked.Detail.ShouldStartWith("Undoing debit-source ran out of retries: ");
    }

    [Theory]
    [InlineData(250, "JPY", 250L)]
    [InlineData(0.5, "USD", 50L)]
    public async Task The_amount_at_risk_follows_the_exponent_of_the_currency(decimal amount, string currency, long minor)
    {
        var (saga, definition) = await ParkAsync(Transfer(amount, currency));

        ParkedTransfer.Describe(definition, saga)!.AmountAtRiskMinor.ShouldBe(minor);
    }

    [Fact]
    public async Task A_transfer_stored_before_its_currency_was_recorded_still_parks_as_money_at_risk_with_an_amount_it_cannot_count()
    {
        var (saga, definition) = await ParkAsync(Transfer(10m, null));

        var parked = ParkedTransfer.Describe(definition, saga)!;

        parked.MoneyAtRisk.ShouldBeTrue();
        parked.AmountAtRiskMinor.ShouldBeNull();
        parked.Detail.ShouldContain("cannot be counted in minor units");
    }

    [Fact]
    public async Task A_transfer_parked_after_the_credit_landed_puts_no_money_at_risk_and_gets_a_day()
    {
        var (saga, definition) = await ParkAsync(Transfer(10m, "BRL"), Credits.Land, notifyFails: true);

        var parked = ParkedTransfer.Describe(definition, saga)!;
        var item = AttentionItem.Open(parked, Now);

        parked.Step.ShouldBe("notify-participants");
        parked.Compensating.ShouldBeFalse();
        parked.MoneyAtRisk.ShouldBeFalse();
        parked.AmountAtRiskMinor.ShouldBe(0);
        item.DueAt.ShouldBe(Now.AddHours(24));
    }

    [Theory]
    [InlineData("debit", "debit-source", 150, 50)]
    [InlineData("credit", "credit-destination", 150, 50)]
    public async Task A_transfer_parked_with_its_outcome_unknown_cannot_be_compensated_by_force_and_a_resume_moves_the_money_exactly_once(
        string lost, string step, int source, int destination)
    {
        var ledger = new LossyLedger { Lossy = lost };
        var context = Transfer(50m, "BRL");
        ledger.Balances[context.FromAccountId] = 200m;
        ledger.Balances[context.ToAccountId] = 0m;
        var definition = TransferSaga.Define(ledger, new Notifier(false));
        var store = new InMemorySagaStateStore();
        var orchestrator = new SagaOrchestrator<TransferContext>(definition, store, SagaRetryPolicy.Immediate(2), TimeProvider.System);

        var parked = await orchestrator.RunAsync(context.TransferId, context, CancellationToken.None);
        var forced = await orchestrator.CompensateParkedAsync(context.TransferId, CancellationToken.None);
        var afterRefusal = (await store.LoadAsync(context.TransferId, CancellationToken.None))!;
        var balancesWhileParked = (ledger.Balances[context.FromAccountId], ledger.Balances[context.ToAccountId]);
        ledger.Lossy = null;
        var resumed = await orchestrator.ResumeParkedAsync(context.TransferId, CancellationToken.None);

        parked.History[^1].ShouldBe($"{step}:outcome_unknown");
        forced.IsFailure.ShouldBeTrue();
        forced.Error.ShouldBe(SagaErrors.OutcomeUnknown);
        afterRefusal.Status.ShouldBe(SagaStatus.NeedsAttention);
        afterRefusal.Version.ShouldBe(parked.Version);
        definition.IsUnsettled(afterRefusal).ShouldBeTrue();
        ParkedTransfer.Describe(definition, afterRefusal)!.MoneyAtRisk.ShouldBeTrue();
        balancesWhileParked.ShouldBe(lost == "debit" ? (150m, 0m) : (150m, 50m));
        resumed.Value.Status.ShouldBe(SagaStatus.Completed);
        resumed.Value.History.ShouldNotContain("compensation_forced");
        ledger.Balances[context.FromAccountId].ShouldBe(source);
        ledger.Balances[context.ToAccountId].ShouldBe(destination);
    }

    [Fact]
    public void Only_a_parked_transfer_is_described()
    {
        var context = Transfer(10m, "BRL");

        ParkedTransfer.Describe(Definition(), Saga(context, SagaStatus.Compensating, 1, 0, Now)).ShouldBeNull();
        ParkedTransfer.Describe(Definition(), Saga(context, SagaStatus.Completed, 3, -1, Now)).ShouldBeNull();
    }

    [Fact]
    public async Task An_item_has_a_deadline_an_owner_and_a_history_and_closes_only_when_the_transfer_finishes()
    {
        var (saga, definition) = await ParkAsync(Transfer(5m, "BRL"));
        var opened = AttentionItem.Open(ParkedTransfer.Describe(definition, saga)!, Now);

        var assigned = opened.Assign("ana", "lead", Now.AddMinutes(1)).Value;
        var again = assigned.Assign("ana", "lead", Now.AddMinutes(2)).Value;
        var acted = assigned.Acted("resumed", "bruno", "Accounts is back.", Now.AddMinutes(3));
        var closed = acted.Close(SagaStatus.Compensated, Now.AddMinutes(4));

        opened.Status.ShouldBe(AttentionStatus.Open);
        opened.DueAt.ShouldBe(Now.AddHours(4));
        opened.IsOverdue(Now.AddHours(5)).ShouldBeTrue();
        assigned.Status.ShouldBe(AttentionStatus.InProgress);
        assigned.Owner.ShouldBe("ana");
        again.ShouldBeSameAs(assigned);
        opened.Assign(" ", "lead", Now).Error.ShouldBe(AttentionErrors.OwnerRequired);
        acted.Owner.ShouldBe("ana");
        opened.Acted("resumed", "bruno", "Accounts is back.", Now).Owner.ShouldBe("bruno");
        closed.Status.ShouldBe(AttentionStatus.Resolved);
        closed.Resolution.ShouldBe("The transfer finished as Compensated.");
        closed.ResolvedAt.ShouldBe(Now.AddMinutes(4));
        closed.IsOverdue(Now.AddHours(5)).ShouldBeFalse();
        closed.Assign("ana", "lead", Now).Error.ShouldBe(AttentionErrors.AlreadyResolved);
        closed.History.Select(h => h.Action).ShouldBe(["opened", "assigned", "resumed", "closed"]);
        closed.Version.ShouldBe(4);
    }

    [Fact]
    public async Task An_item_follows_its_transfer_when_it_parks_again_and_keeps_its_owner()
    {
        var (saga, definition) = await ParkAsync(Transfer(5m, "BRL"));
        var parked = ParkedTransfer.Describe(definition, saga)!;
        var item = AttentionItem.Open(parked, Now).Assign("ana", "lead", Now).Value.Acted("resumed", "ana", "Retry.", Now);
        var parkedAgain = parked with { SagaVersion = parked.SagaVersion + 3 };

        var followed = item.ParkedAgain(parkedAgain, Now.AddHours(1));

        item.IsBehind(parked).ShouldBeFalse();
        item.IsBehind(parkedAgain).ShouldBeTrue();
        item.Close(SagaStatus.Completed, Now).IsBehind(parked).ShouldBeTrue();
        followed.Status.ShouldBe(AttentionStatus.InProgress);
        followed.Owner.ShouldBe("ana");
        followed.DueAt.ShouldBe(Now.AddHours(5));
        followed.ParkedVersion.ShouldBe(parkedAgain.SagaVersion);
        followed.History[^1].Action.ShouldBe("parked_again");
    }

    [Fact]
    public void Money_in_transit_counts_debits_that_have_neither_landed_nor_come_back_per_currency_and_age()
    {
        var waitingCredit = Transfer(10.50m, "BRL");
        var refunding = Transfer(5m, "BRL", tenant: "ACME");
        var parked = Transfer(7m, "USD");
        var legacy = Transfer(3m, null);
        var definition = Definition();
        var sagas = new[]
        {
            Saga(waitingCredit, SagaStatus.Running, 1, -1, Now.AddMinutes(-2)),
            Saga(refunding, SagaStatus.Compensating, 1, 0, Now.AddMinutes(-30)),
            Saga(parked, SagaStatus.NeedsAttention, 1, 0, Now.AddHours(-2)),
            Saga(legacy, SagaStatus.Running, 1, -1, Now.AddDays(-2)),
            Saga(Transfer(99m, "BRL", tenant: "other"), SagaStatus.Running, 1, -1, Now.AddMinutes(-1)),
            Saga(Transfer(99m, "BRL"), SagaStatus.Running, 0, -1, Now.AddMinutes(-1)),
            Saga(Transfer(99m, "BRL"), SagaStatus.Running, 2, -1, Now.AddMinutes(-1)),
            Saga(Transfer(99m, "BRL"), SagaStatus.Compensated, 1, -1, Now.AddMinutes(-1)),
            Saga(Transfer(99m, "BRL"), SagaStatus.NeedsAttention, 2, -1, Now.AddMinutes(-1)),
        };

        var report = MoneyInTransit.From(definition, "Acme", sagas, Now, truncated: false);

        report.TenantId.ShouldBe("acme");
        report.Transfers.ShouldBe(4);
        report.OldestAgeSeconds.ShouldBe((long)TimeSpan.FromDays(2).TotalSeconds);
        report.Totals.ShouldBe([new TransitTotal("BRL", 1550, 2), new TransitTotal("USD", 700, 1), new TransitTotal(null, null, 1)]);
        report.Buckets.ShouldBe(
        [
            new TransitBucket("under_5m", "BRL", 1050, 1), new TransitBucket("5m_to_1h", "BRL", 500, 1), new TransitBucket("1h_to_24h", "USD", 700, 1),
            new TransitBucket("over_24h", null, null, 1),
        ]);
        report.Lines.Select(l => l.TransferId).ShouldBe([legacy.TransferId, parked.TransferId, refunding.TransferId, waitingCredit.TransferId]);
        report.Lines.Single(l => l.TransferId == parked.TransferId).Parked.ShouldBeTrue();
        report.Truncated.ShouldBeFalse();
    }

    [Fact]
    public void Nothing_in_transit_reports_zero_and_no_buckets()
    {
        var report = MoneyInTransit.From(Definition(), "acme", [], Now, truncated: false);

        report.Transfers.ShouldBe(0);
        report.OldestAgeSeconds.ShouldBe(0);
        report.Totals.ShouldBeEmpty();
        report.Buckets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, "under_5m")]
    [InlineData(299, "under_5m")]
    [InlineData(300, "5m_to_1h")]
    [InlineData(3599, "5m_to_1h")]
    [InlineData(3600, "1h_to_24h")]
    [InlineData(86_399, "1h_to_24h")]
    [InlineData(86_400, "over_24h")]
    public void Age_buckets_have_closed_lower_bounds(int seconds, string bucket) =>
        MoneyInTransit.BucketOf(TimeSpan.FromSeconds(seconds)).ShouldBe(bucket);
}
