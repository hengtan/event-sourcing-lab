using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

[EventType("counter.created.v1")]
public sealed record CounterCreated(Guid EventId, DateTimeOffset OccurredAt, Guid CounterId) : DomainEvent(EventId, OccurredAt);

[EventType("counter.incremented.v1")]
public sealed record Incremented(Guid EventId, DateTimeOffset OccurredAt, int By) : DomainEvent(EventId, OccurredAt);

public sealed class Counter : AggregateRoot<Guid>
{
    private Counter()
    {
    }

    public int Total { get; private set; }

    public static Counter Create(Guid id)
    {
        var c = new Counter();
        c.Raise(new CounterCreated(Guid.NewGuid(), DateTimeOffset.UtcNow, id));
        return c;
    }

    public Result Increment(int by)
    {
        Raise(new Incremented(Guid.NewGuid(), DateTimeOffset.UtcNow, by));
        return Result.Success();
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case CounterCreated e:
                Id = e.CounterId;
                break;
            case Incremented e:
                Total += e.By;
                break;
        }
    }
}

public class EventSourcingTests
{
    private static (EventSourcedRepository<Counter, Guid> Repo, InMemoryEventStore Store) NewRepo()
    {
        var store = new InMemoryEventStore();
        return (new EventSourcedRepository<Counter, Guid>(store, "counter"), store);
    }

    [Fact]
    public async Task Save_then_load_restores_state_and_version()
    {
        var (repo, _) = NewRepo();
        var counter = Counter.Create(Guid.NewGuid());
        counter.Increment(2);
        counter.Increment(3);

        await repo.SaveAsync(counter, null, CancellationToken.None);
        var loaded = await repo.LoadAsync(counter.Id, CancellationToken.None);

        loaded.ShouldNotBeNull();
        loaded.Total.ShouldBe(5);
        loaded.Version.ShouldBe(2);
        counter.Version.ShouldBe(2);
        counter.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task Stale_aggregate_is_rejected_by_expected_revision()
    {
        var (repo, _) = NewRepo();
        var counter = Counter.Create(Guid.NewGuid());
        counter.Increment(1);
        await repo.SaveAsync(counter, null, CancellationToken.None);

        var a = (await repo.LoadAsync(counter.Id, CancellationToken.None))!;
        var b = (await repo.LoadAsync(counter.Id, CancellationToken.None))!;
        a.Increment(1);
        b.Increment(1);

        await repo.SaveAsync(a, null, CancellationToken.None);
        await Should.ThrowAsync<ConcurrencyException>(() => repo.SaveAsync(b, null, CancellationToken.None));
    }

    [Fact]
    public async Task Creating_the_same_aggregate_twice_conflicts()
    {
        var (repo, _) = NewRepo();
        var id = Guid.NewGuid();
        var first = Counter.Create(id);
        first.Increment(1);
        var second = Counter.Create(id);
        second.Increment(1);

        await repo.SaveAsync(first, null, CancellationToken.None);
        await Should.ThrowAsync<ConcurrencyException>(() => repo.SaveAsync(second, null, CancellationToken.None));
    }

    [Fact]
    public async Task Executor_retries_concurrent_writers_until_all_win()
    {
        var (repo, _) = NewRepo();
        var executor = new AggregateExecutor<Counter, Guid>(repo);
        var counter = Counter.Create(Guid.NewGuid());
        counter.Increment(0);
        await repo.SaveAsync(counter, null, CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            executor.ExecuteAsync(counter.Id, c => c.Increment(1), null, CancellationToken.None)));

        results.ShouldAllBe(r => r.IsSuccess);
        (await repo.LoadAsync(counter.Id, CancellationToken.None))!.Total.ShouldBe(4);
    }

    [Fact]
    public async Task Executor_gives_up_after_the_attempts_its_retry_policy_allows()
    {
        var (repo, _) = NewRepo();
        var executor = new AggregateExecutor<Counter, Guid>(repo);
        var counter = Counter.Create(Guid.NewGuid());
        await repo.SaveAsync(counter, null, CancellationToken.None);
        var attempts = 0;

        var result = await executor.ExecuteAsync(counter.Id, c =>
        {
            attempts++;
            var rival = repo.LoadAsync(counter.Id, CancellationToken.None).Result!;
            rival.Increment(1);
            repo.SaveAsync(rival, null, CancellationToken.None).Wait();
            return c.Increment(1);
        }, null, CancellationToken.None, retry: new ConcurrencyRetry(3, TimeSpan.FromMilliseconds(5)));

        result.Error.Code.ShouldBe("aggregate.concurrency");
        attempts.ShouldBe(3);
    }

    [Fact]
    public void Retry_backoff_is_zero_by_default_and_never_exceeds_its_cap()
    {
        ConcurrencyRetry.Default.MaxAttempts.ShouldBe(5);
        ConcurrencyRetry.Default.DelayBefore(4).ShouldBe(TimeSpan.Zero);

        var cap = TimeSpan.FromMilliseconds(50);
        var capped = new ConcurrencyRetry(30, cap);
        Enumerable.Range(2, 40).Select(capped.DelayBefore).ShouldAllBe(d => d >= TimeSpan.Zero && d <= cap);
    }

    [Fact]
    public async Task The_in_memory_store_reads_the_newest_event_of_a_stream()
    {
        var (repo, store) = NewRepo();
        var counter = Counter.Create(Guid.NewGuid());
        counter.Increment(7);
        await repo.SaveAsync(counter, null, CancellationToken.None);

        var last = await store.ReadLastAsync(StreamId.For("counter", counter.Id), CancellationToken.None);

        last!.Revision.ShouldBe(1);
        ((Incremented)last.Data).By.ShouldBe(7);
        (await store.ReadLastAsync(StreamId.For("counter", Guid.NewGuid()), CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Executor_reports_not_found()
    {
        var (repo, _) = NewRepo();
        var executor = new AggregateExecutor<Counter, Guid>(repo);

        var result = await executor.ExecuteAsync(Guid.NewGuid(), c => c.Increment(1), null, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.NotFound);
    }

    [Fact]
    public void Serializer_round_trips_events_through_stable_type_names()
    {
        var registry = new EventTypeRegistry([typeof(Incremented).Assembly]);
        var serializer = new EventSerializer(registry);
        var original = new Incremented(Guid.NewGuid(), DateTimeOffset.UtcNow, 7);

        var bytes = EventSerializer.Serialize(original);
        var restored = serializer.Deserialize(registry.NameOf(typeof(Incremented)), bytes);

        registry.NameOf(typeof(Incremented)).ShouldBe("counter.incremented.v1");
        restored.ShouldBe(original);
    }

    [Fact]
    public void Registry_fails_fast_on_unknown_type_name()
    {
        var registry = new EventTypeRegistry([typeof(Incremented).Assembly]);
        Should.Throw<UnknownEventTypeException>(() => registry.TypeOf("nope.v1"));
    }
}
