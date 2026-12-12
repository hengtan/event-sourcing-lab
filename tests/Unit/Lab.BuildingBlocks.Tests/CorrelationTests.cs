using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Messaging;
using Lab.Sagas;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public sealed class CorrelationReadingStep(List<string?> seen) : SagaStep<Ctx>
{
    public override string Name => "reads-correlation";

    public override StepKind Kind => StepKind.Pivot;

    public override Task<Result> ExecuteAsync(Ctx context, SagaStepContext step, CancellationToken ct)
    {
        seen.Add(CorrelationContext.Current);
        return Task.FromResult(Result.Success());
    }

    public override Task CompensateAsync(Ctx context, SagaStepContext step, CancellationToken ct) => Task.CompletedTask;
}

public class CorrelationTests
{
    [Fact]
    public void Nothing_is_current_until_a_scope_begins_and_the_previous_id_returns_when_it_ends()
    {
        CorrelationContext.Current.ShouldBeNull();
        using (CorrelationContext.Begin("outer"))
        {
            using (CorrelationContext.Begin("inner"))
            {
                CorrelationContext.Current.ShouldBe("inner");
            }

            CorrelationContext.Current.ShouldBe("outer");
        }

        CorrelationContext.Current.ShouldBeNull();
    }

    [Theory]
    [InlineData("corr-1")]
    [InlineData("0f8fad5bd9cb469fa16570867728950e")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("web.session_9:step-2")]
    public void An_id_made_of_letters_digits_and_a_few_separators_is_kept_as_sent(string sent)
    {
        CorrelationContext.Accept(sent).ShouldBe(sent);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a\u0001b")]
    [InlineData("a\r\nb")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("caf\u00e9")]
    public void An_id_that_is_empty_or_has_a_control_character_or_any_character_outside_the_set_is_replaced_by_a_new_one(string? sent)
    {
        var accepted = CorrelationContext.Accept(sent);

        accepted.ShouldNotBe(sent);
        CorrelationContext.IsValid(accepted).ShouldBeTrue();
    }

    [Fact]
    public void An_id_is_kept_up_to_the_length_limit_and_replaced_beyond_it()
    {
        var atLimit = new string('a', CorrelationContext.MaxIdLength);
        var tooLong = new string('a', CorrelationContext.MaxIdLength + 1);

        CorrelationContext.Accept(atLimit).ShouldBe(atLimit);
        CorrelationContext.Accept(tooLong).ShouldNotBe(tooLong);
    }

    [Fact]
    public async Task The_id_follows_the_async_call_chain_and_parallel_requests_never_mix()
    {
        async Task<string?> Work(string id)
        {
            using var scope = CorrelationContext.Begin(id);
            await Task.Delay(5);
            return await Task.Run(async () =>
            {
                await Task.Yield();
                return CorrelationContext.Current;
            });
        }

        var seen = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Work($"req-{i}")));

        seen.ShouldBe(Enumerable.Range(0, 30).Select(i => (string?)$"req-{i}"));
    }

    [Fact]
    public async Task An_emitted_integration_event_carries_the_current_correlation_id()
    {
        var outbox = new InMemoryOutboxStore();

        using (CorrelationContext.Begin("corr-1"))
        {
            await outbox.EmitAsync(TimeProvider.System, "thing.happened.v1", new { A = 1 }, "k", default);
        }

        await outbox.EmitAsync(TimeProvider.System, "thing.happened.v1", new { A = 2 }, "k", default);

        var pending = await outbox.FetchPendingAsync(10, default);
        pending.Select(m => m.CorrelationId).Order().ToList().ShouldBe([null, "corr-1"]);
    }

    [Fact]
    public async Task A_domain_event_saved_during_a_request_records_the_correlation_id_in_its_metadata()
    {
        var store = new InMemoryEventStore();
        var repo = new EventSourcedRepository<Counter, Guid>(store, "counter");
        var executor = new AggregateExecutor<Counter, Guid>(repo);
        var counter = Counter.Create(Guid.NewGuid());
        using (CorrelationContext.Begin("corr-2"))
        {
            (await executor.CreateAsync(counter, new EventMetadata(CausationId: "key-1"), default)).IsSuccess.ShouldBeTrue();
            (await executor.ExecuteAsync(counter.Id, c => c.Increment(1), null, default)).IsSuccess.ShouldBeTrue();
        }

        var events = await store.ReadStreamAsync(StreamId.For("counter", counter.Id), 0, default);

        events.ShouldAllBe(e => e.Metadata.CorrelationId == "corr-2");
        events[0].Metadata.CausationId.ShouldBe("key-1");
    }

    [Fact]
    public async Task An_explicit_correlation_id_wins_over_the_ambient_one()
    {
        var store = new InMemoryEventStore();
        var executor = new AggregateExecutor<Counter, Guid>(new EventSourcedRepository<Counter, Guid>(store, "counter"));
        var counter = Counter.Create(Guid.NewGuid());

        using (CorrelationContext.Begin("ambient"))
        {
            await executor.CreateAsync(counter, new EventMetadata(CorrelationId: "explicit"), default);
        }

        (await store.ReadStreamAsync(StreamId.For("counter", counter.Id), 0, default)).Single().Metadata.CorrelationId.ShouldBe("explicit");
    }

    [Fact]
    public async Task A_saga_resumed_after_a_crash_in_another_context_still_runs_under_its_original_correlation_id()
    {
        var seen = new List<string?>();
        var store = new InMemorySagaStateStore();
        var orchestrator = new SagaOrchestrator<Ctx>(
            SagaDefinition<Ctx>.Create("s", new CorrelationReadingStep(seen)), store, SagaRetryPolicy.Immediate(1), TimeProvider.System);
        var id = Guid.NewGuid();

        using (CorrelationContext.Begin("corr-saga"))
        {
            await orchestrator.StartAsync(id, new Ctx("x"), default);
        }

        CorrelationContext.Current.ShouldBeNull();
        var finished = await orchestrator.ResumeAsync(id, default);

        finished.Status.ShouldBe(SagaStatus.Completed);
        finished.CorrelationId.ShouldBe("corr-saga");
        seen.ShouldBe(["corr-saga"]);
        CorrelationContext.Current.ShouldBeNull();
    }
}
