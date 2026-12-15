using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Projections;
using Lab.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Accounts.Tests;

public class Phase2Tests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    private sealed class SpyStore(InMemoryEventStore inner) : IEventStore
    {
        public List<long> ReadFrom { get; } = [];

        public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct)
        {
            ReadFrom.Add(fromRevision);
            return inner.ReadStreamAsync(stream, fromRevision, ct);
        }

        public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

        public Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct) =>
            inner.AppendAsync(stream, expected, events, ct);
    }

    private sealed class BrokenSnapshots : ISnapshotStore
    {
        public Task<Snapshot?> LoadAsync(StreamId stream, CancellationToken ct) => Task.FromResult<Snapshot?>(null);

        public Task SaveAsync(Snapshot snapshot, CancellationToken ct) => throw new InvalidOperationException("disk full");
    }

    private static IDomainEvent[] Canonical(Guid id) =>
    [
        new AccountOpened(Guid.NewGuid(), T0, id, Guid.NewGuid(), "BRL"),
        new MoneyDeposited(Guid.NewGuid(), T0.AddHours(1), 1_000_000, "BRL", null),
        new MoneyWithdrawn(Guid.NewGuid(), T0.AddHours(2), 150_000, "BRL", null),
        new MoneyTransferred(Guid.NewGuid(), T0.AddHours(3), 200_000, "BRL", Guid.NewGuid(), "pix-1"),
        new CardPurchaseAuthorized(Guid.NewGuid(), T0.AddDays(40), 85_000, "BRL", "Mercado Livre", null),
    ];

    private static SubscribedEvent Sub(long pos, Guid id, long rev, IDomainEvent e) =>
        new(pos, StreamId.For("account", id), rev, e, EventMetadata.Empty);

    private static Task<AccountReadModel> WaitForVersion(InMemoryReadModelStore<AccountReadModel> store, Guid id, long version) =>
        Eventually.AsyncValue(async () => await store.GetAsync(id.ToString(), default) is { } m && m.Version == version ? m : null);

    [Fact]
    public void Projector_replay_of_the_canonical_stream_builds_balance_and_statement()
    {
        var id = Guid.NewGuid();
        AccountReadModel? model = null;
        var events = Canonical(id);
        for (var i = 0; i < events.Length; i++)
        {
            model = AccountProjector.Apply(model, Sub(i, id, i, events[i]));
        }

        model!.Balance.ShouldBe(5_650m);
        model.Version.ShouldBe(4);
        model.Statement.Select(l => l.Kind).ShouldBe(["account-opened", "deposit", "withdrawal", "transfer-out", "card-purchase"]);
    }

    [Fact]
    public void Projector_rejects_an_event_that_arrives_before_the_account_was_opened()
    {
        var id = Guid.NewGuid();
        Should.Throw<InvalidOperationException>(() =>
            AccountProjector.Apply(null, Sub(0, id, 0, new MoneyDeposited(Guid.NewGuid(), T0, 100, "BRL", null))));
    }

    [Fact]
    public async Task Snapshot_is_written_at_the_boundary_and_load_reads_only_newer_events()
    {
        var spy = new SpyStore(new InMemoryEventStore());
        var snapshots = new InMemorySnapshotStore();
        var repo = new SnapshottingRepository<Account, Guid, AccountState>(spy, snapshots, "account", every: 3);

        var account = Account.Open(Guid.NewGuid(), Guid.NewGuid(), "BRL", T0).Value;
        account.Deposit(100m, T0, "r1");
        account.Deposit(50m, T0, "r2");
        await repo.SaveAsync(account, null, default);

        var snapshot = await snapshots.LoadAsync(StreamId.For("account", account.Id), default);
        snapshot.ShouldNotBeNull();
        snapshot.Revision.ShouldBe(2);

        var loaded = await repo.LoadAsync(account.Id, default);
        spy.ReadFrom.Last().ShouldBe(3);
        loaded!.Balance.ShouldBe(150m);
        loaded.Version.ShouldBe(2);

        loaded.Deposit(50m, T0, "r2");
        loaded.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task Snapshot_plus_new_events_equals_a_full_replay()
    {
        var store = new InMemoryEventStore();
        var withSnap = new SnapshottingRepository<Account, Guid, AccountState>(store, new InMemorySnapshotStore(), "account", every: 2);
        var plain = new EventSourcedRepository<Account, Guid>(store, "account");

        var account = Account.Open(Guid.NewGuid(), Guid.NewGuid(), "BRL", T0).Value;
        account.Deposit(10m, T0);
        await withSnap.SaveAsync(account, null, default);
        var again = (await withSnap.LoadAsync(account.Id, default))!;
        again.Withdraw(3m, T0);
        again.Deposit(1m, T0, "x");
        await withSnap.SaveAsync(again, null, default);

        var a = (await withSnap.LoadAsync(account.Id, default))!;
        var b = (await plain.LoadAsync(account.Id, default))!;

        a.Balance.ShouldBe(b.Balance);
        a.Version.ShouldBe(b.Version);
    }

    [Fact]
    public async Task Failing_snapshot_store_never_fails_the_command()
    {
        var store = new InMemoryEventStore();
        var repo = new SnapshottingRepository<Account, Guid, AccountState>(store, new BrokenSnapshots(), "account", every: 1);
        var account = Account.Open(Guid.NewGuid(), Guid.NewGuid(), "BRL", T0).Value;

        await repo.SaveAsync(account, null, default);

        (await new EventSourcedRepository<Account, Guid>(store, "account").LoadAsync(account.Id, default)).ShouldNotBeNull();
    }

    private sealed class ProjectionFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public ProjectionFixture(
            InMemoryEventStore? events = null,
            InMemoryReadModelStore<AccountReadModel>? accounts = null,
            InMemoryReadModelStore<MonthlySpending>? spending = null)
        {
            Events = events ?? new InMemoryEventStore();
            Accounts = accounts ?? new InMemoryReadModelStore<AccountReadModel>();
            Spending = spending ?? new InMemoryReadModelStore<MonthlySpending>();
            ProjectionRegistration[] regs =
            [
                new(new AccountReadModelProjection(Accounts, new InProcessAccountChangeNotifier(), HotCaches.Default()), "account"),
                new(new MonthlySpendingProjection(Spending), "account"),
            ];
            Host = new ProjectionHost(regs, Events, NullLogger<ProjectionHost>.Instance);
            _ = Host.StartAsync(_cts.Token);
        }

        public InMemoryEventStore Events { get; }
        public InMemoryReadModelStore<AccountReadModel> Accounts { get; }
        public InMemoryReadModelStore<MonthlySpending> Spending { get; }
        public ProjectionHost Host { get; }

        public async Task AppendAsync(Guid id, IReadOnlyList<IDomainEvent> events, ExpectedRevision expected) =>
            await Events.AppendAsync(StreamId.For("account", id), expected, [.. events.Select(e => new NewEvent(e, EventMetadata.Empty))], default);

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            await Host.StopAsync(default);
        }
    }

    [Fact]
    public async Task Projection_converges_and_rebuild_from_zero_gives_the_same_result()
    {
        await using var fx = new ProjectionFixture();
        var id = Guid.NewGuid();
        await fx.AppendAsync(id, Canonical(id), ExpectedRevision.NoStream);

        var model = await WaitForVersion(fx.Accounts, id, 4);
        model.Balance.ShouldBe(5_650m);

        await fx.Host.RebuildAsync(AccountReadModelProjection.ProjectionName, default);
        var rebuilt = await WaitForVersion(fx.Accounts, id, 4);

        rebuilt.Balance.ShouldBe(model.Balance);
        rebuilt.Statement.ShouldBe(model.Statement);
    }

    [Fact]
    public async Task A_restarted_projection_resumes_from_its_checkpoint_without_duplicating()
    {
        var events = new InMemoryEventStore();
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var spending = new InMemoryReadModelStore<MonthlySpending>();
        var id = Guid.NewGuid();
        var all = Canonical(id);

        await using (var first = new ProjectionFixture(events, accounts, spending))
        {
            await first.AppendAsync(id, all[..3], ExpectedRevision.NoStream);
            await WaitForVersion(accounts, id, 2);
        }

        await using var second = new ProjectionFixture(events, accounts, spending);
        await second.AppendAsync(id, all[3..], ExpectedRevision.At(2));
        var model = await WaitForVersion(accounts, id, 4);

        model.Statement.Length.ShouldBe(5);
        model.Balance.ShouldBe(5_650m);
    }

    [Fact]
    public async Task Second_projection_sums_spending_per_month_over_the_same_events()
    {
        await using var fx = new ProjectionFixture();
        var id = Guid.NewGuid();
        await fx.AppendAsync(id, Canonical(id), ExpectedRevision.NoStream);

        var october = await Eventually.AsyncValue(async () =>
            await fx.Spending.GetAsync($"{id}:2026-10", default) is { Spent: 3_500m } m ? m : null);
        var december = await Eventually.AsyncValue(() => fx.Spending.GetAsync($"{id}:2026-12", default));

        october.Spent.ShouldBe(3_500m);
        december.Spent.ShouldBe(850m);
    }

    [Fact]
    public async Task Time_travel_returns_the_balance_at_a_past_instant()
    {
        var store = new InMemoryEventStore();
        var ledger = new AccountLedger(new EventSourcedRepository<Account, Guid>(store, "account"), store);
        var id = Guid.NewGuid();
        await store.AppendAsync(StreamId.For("account", id), ExpectedRevision.NoStream,
            [.. Canonical(id).Select(e => new NewEvent(e, EventMetadata.Empty))], default);

        (await ledger.GetBalanceAtAsync(id, T0.AddMinutes(30), default))!.Balance.ShouldBe(0m);
        (await ledger.GetBalanceAtAsync(id, T0.AddHours(1).AddMinutes(1), default))!.Balance.ShouldBe(10_000m);
        (await ledger.GetBalanceAtAsync(id, T0.AddHours(2).AddMinutes(1), default))!.Balance.ShouldBe(8_500m);
        (await ledger.GetBalanceAtAsync(id, T0.AddYears(1), default))!.Balance.ShouldBe(5_650m);
        (await ledger.GetBalanceAtAsync(Guid.NewGuid(), T0, default)).ShouldBeNull();
    }
}
