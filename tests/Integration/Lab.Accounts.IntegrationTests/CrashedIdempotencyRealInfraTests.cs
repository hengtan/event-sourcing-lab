using EventStore.Client;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.Mongo;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The crash window against the stores Accounts runs on: EventStoreDB for the events and <see cref="MongoIdempotencyStore"/> for the keys,
/// with the store's own 30 s reservation and a clock the test moves. The unit version of these cases is CrashedIdempotencyTests.
/// </summary>
public class CrashedIdempotencyRealInfraTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class ProcessDiedException() : Exception("The process died between the append and the completion of the key.");

    private sealed class DieBeforeCompleting(IIdempotencyStore inner) : IIdempotencyStore
    {
        public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct) =>
            inner.BeginAsync(scope, key, requestHash, ct);

        public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct) => throw new ProcessDiedException();

        public Task AbortAsync(string scope, string key, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StallFirstAppend(IEventStore inner) : IEventStore
    {
        private int _stalled;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
            inner.ReadStreamAsync(stream, fromRevision, ct);

        public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

        public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _stalled, 1) == 0)
            {
                Reached.TrySetResult();
                await Release.Task;
            }

            return await inner.AppendAsync(stream, expected, events, ct);
        }
    }

    private sealed class Stores : IAsyncDisposable
    {
        private readonly string _database = "lab_test_" + Guid.NewGuid().ToString("N")[..12];
        private readonly MongoClient _mongo = new(RequiresInfraFactAttribute.MongoConnection);
        private readonly EventStoreClient _events = new(EventStoreClientSettings.Create(RequiresInfraFactAttribute.EventStoreConnection));

        public Clock Clock { get; } = new(DateTimeOffset.UtcNow);

        public ServiceProvider Process(Func<IIdempotencyStore, IIdempotencyStore>? keys = null, Func<IEventStore, IEventStore>? events = null)
        {
            var services = new ServiceCollection();
            services.AddAccountsApplication(snapshotEvery: 3, runProjections: false);
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services.AddSingleton<IEventStore>(sp =>
            {
                var store = new EventStoreDbEventStore(_events, sp.GetRequiredService<EventTypeRegistry>(), sp.GetRequiredService<EventSerializer>());
                return events?.Invoke(store) ?? store;
            });
            services.AddSingleton<ISnapshotStore>(new EventStoreDbSnapshotStore(_events));
            var store = new MongoIdempotencyStore(_mongo, _database, Clock);
            services.AddSingleton(keys?.Invoke(store) ?? store);
            return services.BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            await _mongo.DropDatabaseAsync(_database);
            await _events.DisposeAsync();
        }
    }

    private static async Task<Result<TResult>> Send<TCommand, TResult>(IServiceProvider sp, TCommand command)
        where TCommand : ICommand<TResult>
    {
        using var scope = sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    private static async Task<Account> LoadAsync(IServiceProvider sp, Guid id)
    {
        using var scope = sp.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IAggregateRepository<Account, Guid>>().LoadAsync(id, default))!;
    }

    private static async Task<Guid> OpenWithAsync(IServiceProvider sp, decimal balance)
    {
        var id = (await Send<OpenAccountCommand, Guid>(sp, new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()))).Value;
        (await Send<DepositCommand, Unit>(sp, new DepositCommand(id, balance, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        return id;
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Keyed_writes_retried_after_a_crash_and_the_30_second_reservation_apply_once()
    {
        await using var stores = new Stores();
        var setup = stores.Process();
        var account = await OpenWithAsync(setup, 100m);
        var suffix = Guid.NewGuid().ToString("N");

        Func<IServiceProvider, Task<Result<Unit>>>[] writes =
        [
            sp => Send<DepositCommand, Unit>(sp, new DepositCommand(account, 40m, $"d-{suffix}")),
            sp => Send<WithdrawCommand, Unit>(sp, new WithdrawCommand(account, 15m, $"w-{suffix}")),
            sp => Send<AuthorizeCardPurchaseCommand, Unit>(sp, new AuthorizeCardPurchaseCommand(account, 5m, "Padaria", $"c-{suffix}")),
        ];

        var crashed = stores.Process(keys: store => new DieBeforeCompleting(store));
        foreach (var write in writes)
        {
            await Should.ThrowAsync<ProcessDiedException>(() => write(crashed));
        }

        var survivor = stores.Process();
        (await writes[0](survivor)).Error.Code.ShouldBe("idempotency.in_progress");

        stores.Clock.Advance(TimeSpan.FromSeconds(31));
        foreach (var write in writes)
        {
            (await write(survivor)).IsSuccess.ShouldBeTrue();
        }

        var after = await LoadAsync(stores.Process(), account);
        after.Balance.ShouldBe(120m);
        after.Version.ShouldBe(4);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task A_slow_first_attempt_that_appends_after_the_retry_leaves_one_deposit_in_eventstoredb()
    {
        await using var stores = new Stores();
        var account = await OpenWithAsync(stores.Process(), 100m);
        var key = $"slow-{Guid.NewGuid():N}";

        StallFirstAppend? stall = null;
        var slow = stores.Process(events: store => stall = new StallFirstAppend(store));
        var first = Send<DepositCommand, Unit>(slow, new DepositCommand(account, 25m, key));
        await Eventually.Satisfies(() => Task.FromResult(stall?.Reached.Task.IsCompleted == true), reached => reached);

        stores.Clock.Advance(TimeSpan.FromSeconds(31));
        (await Send<DepositCommand, Unit>(stores.Process(), new DepositCommand(account, 25m, key))).IsSuccess.ShouldBeTrue();

        stall!.Release.SetResult();
        (await first).IsSuccess.ShouldBeTrue();

        var after = await LoadAsync(stores.Process(), account);
        after.Balance.ShouldBe(125m);
        after.Version.ShouldBe(2);
    }
}
