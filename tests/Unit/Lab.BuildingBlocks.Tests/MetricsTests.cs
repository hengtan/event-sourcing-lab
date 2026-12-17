using Lab.Application;
using Lab.InMemory;
using Lab.Messaging;
using Lab.Sagas;
using Lab.SharedKernel;
using Lab.TestSupport;

namespace Lab.BuildingBlocks.Tests;

public sealed record PingCommand(string IdempotencyKey, string Body) : ICommand<string>, IIdempotentCommand;

public sealed class PingHandler : ICommandHandler<PingCommand, string>
{
    public Task<Result<string>> HandleAsync(PingCommand command, CancellationToken ct) => Task.FromResult<Result<string>>("pong");
}

public sealed class MetricsTests
{
    private sealed class FixedBacklogStore(OutboxBacklog backlog) : IOutboxStore
    {
        public Task AddAsync(OutboxMessage message, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<OutboxMessage>> FetchPendingAsync(int batchSize, CancellationToken ct) => Task.FromResult<IReadOnlyList<OutboxMessage>>([]);

        public Task MarkPublishedAsync(Guid id, CancellationToken ct) => Task.CompletedTask;

        public Task<OutboxBacklog> GetBacklogAsync(CancellationToken ct) => Task.FromResult(backlog);
    }

    private sealed class NoPublisher : IMessagePublisher
    {
        public Task PublishAsync(OutboxMessage message, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_outbox_gauges_show_how_many_rows_wait_and_how_long_the_oldest_has_waited()
    {
        using var metrics = new MetricRecorder();
        var processor = new OutboxProcessor(new FixedBacklogStore(new OutboxBacklog(7, 42.5)), new NoPublisher());

        await processor.RefreshBacklogAsync(default);

        metrics.Gauge("lab.outbox.pending").ShouldBe(7);
        metrics.Gauge("lab.outbox.oldest_age").ShouldBe(42.5);
    }

    [Fact]
    public async Task A_replayed_write_and_a_reused_key_are_counted_so_a_misbehaving_client_is_visible()
    {
        using var metrics = new MetricRecorder();
        var handler = new IdempotentCommandHandler<PingCommand, string>(new PingHandler(), new InMemoryIdempotencyStore());

        await handler.HandleAsync(new PingCommand("k1", "a"), default);
        await handler.HandleAsync(new PingCommand("k1", "a"), default);
        await handler.HandleAsync(new PingCommand("k1", "different"), default);

        var mine = metrics.Of("lab.idempotency.hits", "command", nameof(PingCommand));
        mine.Count(s => s.Tags["kind"] as string == "replayed").ShouldBe(1);
        mine.Count(s => s.Tags["kind"] as string == "payload_mismatch").ShouldBe(1);
    }

    [Fact]
    public async Task A_saga_counts_its_steps_and_how_it_ended()
    {
        using var metrics = new MetricRecorder();
        var name = "metrics-" + Guid.NewGuid().ToString("N");
        var orchestrator = new SagaOrchestrator<Ctx>(
            SagaDefinition<Ctx>.Create(name, new CorrelationReadingStep([])), new InMemorySagaStateStore(), SagaRetryPolicy.Immediate(1), TimeProvider.System);

        await orchestrator.RunAsync(Guid.NewGuid(), new Ctx("x"), default);

        metrics.Sum("lab.saga.steps", "saga", name).ShouldBe(1);
        metrics.Of("lab.saga.steps", "saga", name).Single().Tags["outcome"].ShouldBe("done");
        metrics.Of("lab.saga.outcomes", "saga", name).Single().Tags["status"].ShouldBe("completed");
    }

    [Fact]
    public void The_saga_watch_gauges_report_what_was_last_seen_on_every_scrape_until_it_changes()
    {
        using var metrics = new MetricRecorder();
        var saga = "metrics-" + Guid.NewGuid().ToString("N");

        LabMetrics.SagaWatched(saga, parked: 1, unsettled: 2, oldestUnsettledAgeSeconds: 420.5);
        metrics.Gauge("lab.saga.parked");
        metrics.Gauge("lab.saga.parked");
        var whileParked = (
            Parked: metrics.Of("lab.saga.parked", "saga", saga).Select(s => s.Value).ToList(),
            Unsettled: metrics.Of("lab.saga.unsettled", "saga", saga)[^1].Value,
            Oldest: metrics.Of("lab.saga.unsettled_oldest_age", "saga", saga)[^1].Value);
        LabMetrics.SagaWatched(saga, parked: 0, unsettled: 0, oldestUnsettledAgeSeconds: -3);
        metrics.Gauge("lab.saga.parked");

        whileParked.Parked.ShouldBe([1, 1]);
        whileParked.Unsettled.ShouldBe(2);
        whileParked.Oldest.ShouldBe(420.5);
        metrics.Of("lab.saga.parked", "saga", saga)[^1].Value.ShouldBe(0);
        metrics.Of("lab.saga.unsettled_oldest_age", "saga", saga)[^1].Value.ShouldBe(0);
    }

    [Fact]
    public void A_read_model_reports_how_stale_the_event_it_just_applied_was()
    {
        using var metrics = new MetricRecorder();
        var projection = "metrics-" + Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

        LabMetrics.EventProjected(projection, now.AddSeconds(-5), new FixedClock(now));

        metrics.Of("lab.projection.event_age", "projection", projection).Single().Value.ShouldBe(5);
        metrics.Sum("lab.projection.applied", "projection", projection).ShouldBe(1);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
