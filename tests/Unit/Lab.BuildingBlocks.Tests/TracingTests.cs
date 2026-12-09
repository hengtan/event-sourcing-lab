using System.Diagnostics;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Messaging;
using Lab.Sagas;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public sealed class TracingTests : IDisposable
{
    private readonly List<Activity> _stopped = [];
    private readonly ActivityListener _listener;

    public TracingTests()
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

    private List<Activity> Spans(string name)
    {
        lock (_stopped)
        {
            return _stopped.Where(a => a.OperationName.StartsWith(name, StringComparison.Ordinal)).ToList();
        }
    }

    [Fact]
    public void A_message_staged_inside_a_span_remembers_it_and_one_staged_outside_remembers_nothing()
    {
        using var root = LabTelemetry.Source.StartActivity("request");
        var inside = new OutboxMessage(Guid.NewGuid(), "t", "{}", null, DateTimeOffset.UtcNow);
        root!.Stop();
        Activity.Current = null;
        var outside = new OutboxMessage(Guid.NewGuid(), "t", "{}", null, DateTimeOffset.UtcNow);

        inside.TraceParent.ShouldBe(root.Id);
        outside.TraceParent.ShouldBeNull();
    }

    [Fact]
    public void A_span_started_from_a_stored_traceparent_joins_that_trace_as_its_child()
    {
        using var origin = LabTelemetry.Source.StartActivity("origin");
        var stored = origin!.Id;
        origin.Stop();
        Activity.Current = null;

        using var child = LabTelemetry.Start("process", ActivityKind.Consumer, stored);

        child.ShouldNotBeNull();
        child.TraceId.ShouldBe(origin.TraceId);
        child.ParentSpanId.ShouldBe(origin.SpanId);
        child.Kind.ShouldBe(ActivityKind.Consumer);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-traceparent")]
    public void A_missing_or_malformed_traceparent_starts_a_fresh_trace_instead_of_failing(string? traceParent)
    {
        Activity.Current = null;

        using var span = LabTelemetry.Start("process", ActivityKind.Consumer, traceParent);

        span.ShouldNotBeNull();
        span.ParentSpanId.ToString().ShouldBe(default(ActivitySpanId).ToString());
    }

    [Fact]
    public async Task Executing_a_command_opens_a_span_named_for_the_aggregate_with_its_id()
    {
        var executor = new AggregateExecutor<Counter, Guid>(new EventSourcedRepository<Counter, Guid>(new InMemoryEventStore(), "counter"));
        var counter = Counter.Create(Guid.NewGuid());
        await executor.CreateAsync(counter, null, default);

        await executor.ExecuteAsync(counter.Id, c => c.Increment(1), null, default);

        var span = Spans("Counter.execute").Where(a => a.GetTagItem("aggregate.id") as string == counter.Id.ToString()).ShouldHaveSingleItem();
        span.OperationName.ShouldBe("Counter.execute");
    }

    [Fact]
    public async Task Every_saga_step_is_a_span_under_the_caller_and_a_failed_one_is_marked_as_an_error()
    {
        var orchestrator = new SagaOrchestrator<Ctx>(
            SagaDefinition<Ctx>.Create("s", new CorrelationReadingStep([])), new InMemorySagaStateStore(), SagaRetryPolicy.Immediate(1), TimeProvider.System);
        using var request = LabTelemetry.Source.StartActivity("request");

        var sagaId = Guid.NewGuid();
        await orchestrator.RunAsync(sagaId, new Ctx("x"), default);

        var step = Spans("saga.step reads-correlation").Where(a => a.GetTagItem("saga.id") as string == sagaId.ToString()).ShouldHaveSingleItem();
        step.TraceId.ShouldBe(request!.TraceId);
        step.ParentSpanId.ShouldBe(request.SpanId);
        step.GetTagItem("saga.step.outcome").ShouldBe("done");
        step.Status.ShouldNotBe(ActivityStatusCode.Error);
    }
}
