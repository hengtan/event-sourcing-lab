using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.Tests;

/// <summary>The reservation rules of <c>MongoIdempotencyStore</c>, kept in memory so the crash window can be replayed step by step.</summary>
public sealed class ExpiringIdempotencyStore(TimeProvider clock) : IIdempotencyStore
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    private sealed record Entry(string Hash, string? Payload, DateTimeOffset StartedAt);

    private readonly Dictionary<(string, string), Entry> _entries = [];
    private readonly Lock _gate = new();

    public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (!_entries.TryGetValue((scope, key), out var existing))
            {
                _entries[(scope, key)] = new Entry(requestHash, null, now);
                return Task.FromResult(new IdempotencyBegin(IdempotencyState.Started));
            }

            if (existing.Hash != requestHash)
            {
                return Task.FromResult(new IdempotencyBegin(IdempotencyState.PayloadMismatch));
            }

            if (existing.Payload is not null)
            {
                return Task.FromResult(new IdempotencyBegin(IdempotencyState.Completed, existing.Payload));
            }

            if (now - existing.StartedAt < StaleAfter)
            {
                return Task.FromResult(new IdempotencyBegin(IdempotencyState.InProgress));
            }

            _entries[(scope, key)] = new Entry(requestHash, null, now);
            return Task.FromResult(new IdempotencyBegin(IdempotencyState.Started));
        }
    }

    public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct)
    {
        lock (_gate)
        {
            _entries[(scope, key)] = _entries[(scope, key)] with { Payload = payload };
        }

        return Task.CompletedTask;
    }

    public Task AbortAsync(string scope, string key, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue((scope, key), out var e) && e.Payload is null)
            {
                _entries.Remove((scope, key));
            }
        }

        return Task.CompletedTask;
    }
}

public sealed class ProcessCrashedException() : Exception("The process died after the event was appended and before the key was completed.");

/// <summary>
/// A process that dies right after the append: the key is never completed and never aborted, because neither the success path nor the
/// catch block of the idempotency decorator gets to run.
/// </summary>
public sealed class CrashBeforeCompleting(IIdempotencyStore inner) : IIdempotencyStore
{
    public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct) =>
        inner.BeginAsync(scope, key, requestHash, ct);

    public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct) => throw new ProcessCrashedException();

    public Task AbortAsync(string scope, string key, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The append reached the store but the answer did not come back, so the decorator sees an exception and releases the key.</summary>
public sealed class FailCompletingOnce(IIdempotencyStore inner) : IIdempotencyStore
{
    private bool _failed;

    public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct) =>
        inner.BeginAsync(scope, key, requestHash, ct);

    public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct)
    {
        if (!_failed)
        {
            _failed = true;
            throw new TimeoutException("The key store did not answer.");
        }

        return inner.CompleteAsync(scope, key, payload, ct);
    }

    public Task AbortAsync(string scope, string key, CancellationToken ct) => inner.AbortAsync(scope, key, ct);
}

/// <summary>Holds the first append until the test lets it go, to play a process that is slow rather than dead.</summary>
public sealed class StallFirstAppend(IEventStore inner) : IEventStore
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

/// <summary>Every account opening that reached the shared store, whichever process appended it.</summary>
public sealed class RecordOpenings(IEventStore inner) : IEventStore
{
    private readonly List<AccountOpened> _appended = [];

    public IReadOnlyList<AccountOpened> Appended
    {
        get
        {
            lock (_appended)
            {
                return [.. _appended];
            }
        }
    }

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        var revision = await inner.AppendAsync(stream, expected, events, ct);
        lock (_appended)
        {
            _appended.AddRange(events.Select(e => e.Data).OfType<AccountOpened>());
        }

        return revision;
    }
}

/// <summary>
/// Two processes share the event store and the key store, as two Accounts replicas share EventStoreDB and Mongo. The first one dies in the
/// window between the append and the completion of the key; the second one gets the retry with the same key.
/// </summary>
public class CrashedIdempotencyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    public sealed record Path(string Name, Func<IServiceProvider, Guid, Guid, string, Task<Result<Unit>>> Run, decimal ExpectedBalance, bool Hot = false)
    {
        public override string ToString() => Name;
    }

    private sealed class Shared
    {
        public ManualClock Clock { get; } = new(T0);
        public InMemoryEventStore Events { get; } = new();
        public InMemorySnapshotStore Snapshots { get; } = new();
        public ExpiringIdempotencyStore Keys { get; }
        public RecordOpenings Openings { get; }

        public Shared()
        {
            Keys = new ExpiringIdempotencyStore(Clock);
            Openings = new RecordOpenings(Events);
        }

        public ServiceProvider Process(Func<IIdempotencyStore, IIdempotencyStore>? keys = null, Func<IEventStore, IEventStore>? events = null)
        {
            var services = new ServiceCollection();
            services.AddAccountsApplication(snapshotEvery: 3, runProjections: false);
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services.Replace(ServiceDescriptor.Singleton<IEventStore>(events?.Invoke(Openings) ?? Openings));
            services.AddSingleton<ISnapshotStore>(Snapshots);
            services.AddSingleton(keys?.Invoke(Keys) ?? Keys);
            return services.BuildServiceProvider();
        }
    }

    private static async Task<Result<TResult>> Send<TCommand, TResult>(IServiceProvider sp, TCommand command)
        where TCommand : ICommand<TResult>
    {
        using var scope = sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    public static TheoryData<Path> Paths() =>
    [
        new Path("deposit without reference",
            (sp, id, _, key) => Send<DepositCommand, Unit>(sp, new DepositCommand(id, 25m, key)), 125m),
        new Path("withdrawal without reference",
            (sp, id, _, key) => Send<WithdrawCommand, Unit>(sp, new WithdrawCommand(id, 25m, key)), 75m),
        new Path("card purchase without reference",
            (sp, id, _, key) => Send<AuthorizeCardPurchaseCommand, Unit>(sp, new AuthorizeCardPurchaseCommand(id, 25m, "Padaria", key)), 75m),
        new Path("transfer debit leg",
            (sp, id, other, key) => Send<TransferOutCommand, Unit>(sp, new TransferOutCommand(id, other, 25m, $"{key}:debit")), 75m),
        new Path("transfer credit leg",
            (sp, id, other, key) => Send<DepositCommand, Unit>(sp, new DepositCommand(id, 25m, $"{key}:credit", $"{key}:credit", other)), 125m),
        new Path("transfer refund leg",
            (sp, id, _, key) => Send<DepositCommand, Unit>(sp, new DepositCommand(id, 25m, $"{key}:refund", $"{key}:refund")), 125m),
        new Path("hot account credit without reference",
            (sp, id, _, key) => Send<DepositCommand, Unit>(sp, new DepositCommand(id, 25m, key)), 125m, Hot: true),
    ];

    private static async Task<(Guid Account, Guid Other)> SeedAsync(IServiceProvider sp, bool hot)
    {
        var account = (await Send<OpenAccountCommand, Guid>(sp, new OpenAccountCommand(Guid.NewGuid(), "BRL", "open-a"))).Value;
        var other = (await Send<OpenAccountCommand, Guid>(sp, new OpenAccountCommand(Guid.NewGuid(), "BRL", "open-b"))).Value;
        (await Send<DepositCommand, Unit>(sp, new DepositCommand(account, 100m, "seed"))).IsSuccess.ShouldBeTrue();
        if (hot)
        {
            using var scope = sp.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<HotAccounts>().EnableAsync(account, 4, default)).IsSuccess.ShouldBeTrue();
        }

        return (account, other);
    }

    private static async Task<decimal> BalanceOf(IServiceProvider sp, Guid id)
    {
        using var scope = sp.CreateScope();
        var account = (await scope.ServiceProvider.GetRequiredService<IAggregateRepository<Account, Guid>>().LoadAsync(id, default))!;
        var hot = await scope.ServiceProvider.GetRequiredService<HotAccounts>().ViewAsync(account, default);
        return hot?.Balance ?? account.Balance;
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_key_retried_after_a_crash_between_append_and_completion_applies_the_command_once(Path path)
    {
        var shared = new Shared();
        var (account, other) = await SeedAsync(shared.Process(), path.Hot);

        var crashed = shared.Process(keys: store => new CrashBeforeCompleting(store));
        await Should.ThrowAsync<ProcessCrashedException>(() => path.Run(crashed, account, other, "crash-key"));

        var survivor = shared.Process();
        (await path.Run(survivor, account, other, "crash-key")).Error.Code.ShouldBe("idempotency.in_progress");

        shared.Clock.Advance(ExpiringIdempotencyStore.StaleAfter + TimeSpan.FromSeconds(1));
        var retried = await path.Run(survivor, account, other, "crash-key");

        retried.IsSuccess.ShouldBeTrue();
        (await BalanceOf(survivor, account)).ShouldBe(path.ExpectedBalance);
        (await path.Run(survivor, account, other, "crash-key")).IsSuccess.ShouldBeTrue();
        (await BalanceOf(survivor, account)).ShouldBe(path.ExpectedBalance);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_key_released_after_an_error_that_followed_the_append_applies_the_command_once(Path path)
    {
        var shared = new Shared();
        var (account, other) = await SeedAsync(shared.Process(), path.Hot);

        var flaky = shared.Process(keys: store => new FailCompletingOnce(store));
        await Should.ThrowAsync<TimeoutException>(() => path.Run(flaky, account, other, "flaky-key"));

        (await path.Run(flaky, account, other, "flaky-key")).IsSuccess.ShouldBeTrue();
        (await BalanceOf(flaky, account)).ShouldBe(path.ExpectedBalance);
    }

    [Fact]
    public async Task A_slow_first_attempt_that_appends_after_the_retry_already_did_is_turned_away_by_the_expected_revision()
    {
        var shared = new Shared();
        var (account, _) = await SeedAsync(shared.Process(), hot: false);

        var stall = new StallFirstAppend(shared.Events);
        var slow = shared.Process(events: _ => stall);
        var first = Send<DepositCommand, Unit>(slow, new DepositCommand(account, 25m, "slow-key"));
        await stall.Reached.Task;

        shared.Clock.Advance(ExpiringIdempotencyStore.StaleAfter + TimeSpan.FromSeconds(1));
        var survivor = shared.Process();
        (await Send<DepositCommand, Unit>(survivor, new DepositCommand(account, 25m, "slow-key"))).IsSuccess.ShouldBeTrue();

        stall.Release.SetResult();
        (await first).IsSuccess.ShouldBeTrue();

        (await BalanceOf(survivor, account)).ShouldBe(125m);
        var deposits = (await shared.Events.ReadStreamAsync(StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, account), 0, default))
            .Select(e => e.Data).OfType<MoneyDeposited>().ToList();
        deposits.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_same_key_on_a_different_operation_of_the_same_account_is_not_mistaken_for_a_repeat()
    {
        var shared = new Shared();
        var sp = shared.Process();
        var (account, _) = await SeedAsync(sp, hot: false);

        (await Send<DepositCommand, Unit>(sp, new DepositCommand(account, 25m, "shared-key"))).IsSuccess.ShouldBeTrue();
        (await Send<WithdrawCommand, Unit>(sp, new WithdrawCommand(account, 10m, "shared-key"))).IsSuccess.ShouldBeTrue();
        (await Send<AuthorizeCardPurchaseCommand, Unit>(sp, new AuthorizeCardPurchaseCommand(account, 5m, "Padaria", "shared-key"))).IsSuccess.ShouldBeTrue();

        (await BalanceOf(sp, account)).ShouldBe(110m);
    }

    [Fact]
    public async Task A_deposit_that_landed_on_the_primary_before_the_account_turned_hot_is_not_credited_again_on_a_shard()
    {
        var shared = new Shared();
        var (account, _) = await SeedAsync(shared.Process(), hot: false);

        var crashed = shared.Process(keys: store => new CrashBeforeCompleting(store));
        await Should.ThrowAsync<ProcessCrashedException>(() => Send<DepositCommand, Unit>(crashed, new DepositCommand(account, 25m, "before-hot")));

        var survivor = shared.Process();
        using (var scope = survivor.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<HotAccounts>().EnableAsync(account, 4, default)).IsSuccess.ShouldBeTrue();
        }

        shared.Clock.Advance(ExpiringIdempotencyStore.StaleAfter + TimeSpan.FromSeconds(1));
        var restarted = shared.Process();
        (await Send<DepositCommand, Unit>(restarted, new DepositCommand(account, 25m, "before-hot"))).IsSuccess.ShouldBeTrue();

        (await BalanceOf(restarted, account)).ShouldBe(125m);
    }

    [Fact]
    public async Task A_retry_that_reaches_a_process_which_already_knows_the_account_is_hot_does_not_credit_a_shard_again()
    {
        var shared = new Shared();
        var (account, _) = await SeedAsync(shared.Process(), hot: false);

        var crashed = shared.Process(keys: store => new CrashBeforeCompleting(store));
        await Should.ThrowAsync<ProcessCrashedException>(() => Send<DepositCommand, Unit>(crashed, new DepositCommand(account, 25m, "before-hot")));

        var survivor = shared.Process();
        using (var scope = survivor.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<HotAccounts>().EnableAsync(account, 4, default)).IsSuccess.ShouldBeTrue();
        }

        survivor.GetRequiredService<HotAccountDirectory>().ShardsOf(account).ShouldBe(4);
        shared.Clock.Advance(ExpiringIdempotencyStore.StaleAfter + TimeSpan.FromSeconds(1));
        (await Send<DepositCommand, Unit>(survivor, new DepositCommand(account, 25m, "before-hot"))).IsSuccess.ShouldBeTrue();
        (await Send<DepositCommand, Unit>(survivor, new DepositCommand(account, 25m, "after-hot"))).IsSuccess.ShouldBeTrue();

        (await BalanceOf(survivor, account)).ShouldBe(150m);
    }

    private static Task<Result<Guid>> Open(IServiceProvider sp, Guid holder, string key, string currency = "BRL", string tenant = "default") =>
        Send<OpenAccountCommand, Guid>(sp, new OpenAccountCommand(holder, currency, key, tenant));

    private static Task<int> AccountsOpenedFor(Shared shared, Guid holder) =>
        Task.FromResult(shared.Openings.Appended.Count(e => e.HolderId == holder));

    [Fact]
    public async Task Opening_an_account_retried_after_a_crash_returns_the_same_account_instead_of_opening_a_second_one()
    {
        var shared = new Shared();
        var holder = Guid.NewGuid();

        var crashed = shared.Process(keys: store => new CrashBeforeCompleting(store));
        await Should.ThrowAsync<ProcessCrashedException>(() => Open(crashed, holder, "open-key"));

        var survivor = shared.Process();
        (await Open(survivor, holder, "open-key")).Error.Code.ShouldBe("idempotency.in_progress");
        shared.Clock.Advance(ExpiringIdempotencyStore.StaleAfter + TimeSpan.FromSeconds(1));
        var first = await Open(survivor, holder, "open-key");
        var again = await Open(survivor, holder, "open-key");

        first.IsSuccess.ShouldBeTrue();
        again.Value.ShouldBe(first.Value);
        (await AccountsOpenedFor(shared, holder)).ShouldBe(1);
    }

    [Fact]
    public async Task Opening_an_account_retried_after_an_error_that_followed_the_append_returns_the_same_account()
    {
        var shared = new Shared();
        var holder = Guid.NewGuid();

        var flaky = shared.Process(keys: store => new FailCompletingOnce(store));
        await Should.ThrowAsync<TimeoutException>(() => Open(flaky, holder, "open-flaky"));
        var retried = await Open(flaky, holder, "open-flaky");

        retried.IsSuccess.ShouldBeTrue();
        (await AccountsOpenedFor(shared, holder)).ShouldBe(1);
        (await Open(flaky, holder, "open-flaky")).Value.ShouldBe(retried.Value);
    }

    [Fact]
    public async Task An_opening_key_belongs_to_one_tenant_and_one_customer()
    {
        var shared = new Shared();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        ServiceProvider OwnKeys() => shared.Process(keys: _ => new ExpiringIdempotencyStore(shared.Clock));

        var aliceUk = (await Open(OwnKeys(), alice, "same-key", "GBP", "uk")).Value;
        var bobUk = (await Open(OwnKeys(), bob, "same-key", "GBP", "uk")).Value;
        var aliceUs = (await Open(OwnKeys(), alice, "same-key", "USD", "us")).Value;
        (await Open(OwnKeys(), alice, "same-key", "GBP", "uk")).Value.ShouldBe(aliceUk);

        new[] { aliceUk, bobUk, aliceUs }.Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public async Task An_opening_key_released_after_an_error_and_sent_again_with_another_currency_is_refused_as_key_reuse()
    {
        var shared = new Shared();
        var holder = Guid.NewGuid();

        var flaky = shared.Process(keys: store => new FailCompletingOnce(store));
        await Should.ThrowAsync<TimeoutException>(() => Open(flaky, holder, "open-reuse"));

        (await Open(flaky, holder, "open-reuse", "USD")).Error.Code.ShouldBe("idempotency.key_reuse");
        (await AccountsOpenedFor(shared, holder)).ShouldBe(1);
    }

    [Fact]
    public void A_derived_id_is_stable_per_operation_owner_and_key_and_is_the_only_version_8_id()
    {
        var id = DerivedId.For("deposit", "account-1", "k");

        DerivedId.For("deposit", "account-1", "k").ShouldBe(id);
        DerivedId.IsDerived(id).ShouldBeTrue();
        new[] { DerivedId.For("deposit", "account-2", "k"), DerivedId.For("withdraw", "account-1", "k"), DerivedId.For("deposit", "account-1", "k2") }
            .ShouldAllBe(other => other != id);
        DerivedId.IsDerived(Guid.CreateVersion7()).ShouldBeFalse();
        DerivedId.IsDerived(Guid.NewGuid()).ShouldBeFalse();
    }

    [Fact]
    public void A_snapshot_keeps_the_derived_ids_so_a_repeat_after_a_restore_is_still_a_no_op()
    {
        var account = Account.Open(Guid.NewGuid(), Guid.NewGuid(), "BRL", T0).Value;
        var eventId = KeyedEventIds.For(account.Id, "deposit", "k");
        account.Deposit(10m, T0, eventId: eventId).IsSuccess.ShouldBeTrue();
        account.Deposit(10m, T0, eventId: Guid.CreateVersion7()).IsSuccess.ShouldBeTrue();

        var restored = Account.FromHistory([]);
        restored.RestoreSnapshot(account.CaptureSnapshot());
        restored.Deposit(10m, T0, eventId: eventId).IsSuccess.ShouldBeTrue();

        restored.Balance.ShouldBe(20m);
        restored.UncommittedEvents.ShouldBeEmpty();
        account.CaptureSnapshot().KeyedEvents.ShouldBe([eventId]);
    }
}
