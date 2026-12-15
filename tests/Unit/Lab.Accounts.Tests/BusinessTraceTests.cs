using System.Diagnostics;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;

namespace Lab.Accounts.Tests;

public sealed class BusinessTraceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly List<Activity> _stopped = [];
    private readonly ActivityListener _listener;

    public BusinessTraceTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == LabTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (_stopped) { _stopped.Add(a); } },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    private Activity SpanOf(Guid account)
    {
        lock (_stopped)
        {
            return _stopped.Last(a => a.OperationName == "Account.execute" && a.GetTagItem("aggregate.id") as string == account.ToString());
        }
    }

    private static async Task<(AggregateExecutor<Account, Guid> Executor, Guid Id)> OpenAsync()
    {
        var executor = new AggregateExecutor<Account, Guid>(new EventSourcedRepository<Account, Guid>(new InMemoryEventStore(), "account"));
        var id = Guid.NewGuid();
        (await executor.CreateAsync(Account.Open(id, Guid.NewGuid(), "BRL", T0).Value, null, default)).IsSuccess.ShouldBeTrue();
        return (executor, id);
    }

    [Fact]
    public async Task A_card_purchase_span_carries_the_command_the_amount_the_merchant_the_versions_and_the_event()
    {
        var (executor, id) = await OpenAsync();
        await new DepositHandler(executor, TimeProvider.System).HandleAsync(new DepositCommand(id, 500m, "k1", null), default);

        var result = await new AuthorizeCardPurchaseHandler(executor, TimeProvider.System)
            .HandleAsync(new AuthorizeCardPurchaseCommand(id, 120m, "Padaria Central", "k2", null), default);

        result.IsSuccess.ShouldBeTrue();
        var span = SpanOf(id);
        span.GetTagItem("command").ShouldBe("card-purchase");
        span.GetTagItem("command.amount").ShouldBe(120d);
        span.GetTagItem("command.merchant").ShouldBe("Padaria Central");
        span.GetTagItem("aggregate.version.before").ShouldBe(1L);
        span.GetTagItem("aggregate.version.after").ShouldBe(2L);
        span.GetTagItem("aggregate.events").ShouldBe("CardPurchaseAuthorized");
    }

    [Fact]
    public async Task A_refused_withdrawal_span_names_the_reason_and_records_no_event()
    {
        var (executor, id) = await OpenAsync();

        var result = await new WithdrawHandler(executor, TimeProvider.System).HandleAsync(new WithdrawCommand(id, 80m, "k3", null), default);

        result.IsFailure.ShouldBeTrue();
        var span = SpanOf(id);
        span.GetTagItem("command").ShouldBe("withdraw");
        span.GetTagItem("command.amount").ShouldBe(80d);
        span.GetTagItem("command.rejected").ShouldBe("account.insufficient_funds");
        span.GetTagItem("aggregate.events").ShouldBeNull();
    }

    [Fact]
    public void The_statement_line_of_a_card_purchase_names_the_merchant_and_other_lines_do_not()
    {
        var id = Guid.NewGuid();
        AccountReadModel? model = null;
        IDomainEvent[] events =
        [
            new AccountOpened(Guid.NewGuid(), T0, id, Guid.NewGuid(), "BRL"),
            new MoneyDeposited(Guid.NewGuid(), T0.AddMinutes(1), 30_000, "BRL", null),
            new CardPurchaseAuthorized(Guid.NewGuid(), T0.AddMinutes(2), 9000, "BRL", "Padaria Central", null),
        ];
        for (var i = 0; i < events.Length; i++)
        {
            model = AccountProjector.Apply(model, new SubscribedEvent(i, StreamId.For("account", id), i, events[i], EventMetadata.Empty));
        }

        model!.Statement.Select(l => l.Merchant).ShouldBe([null, null, "Padaria Central"]);
        model.Balance.ShouldBe(210m);
    }
}
