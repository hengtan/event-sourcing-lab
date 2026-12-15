using System.Diagnostics;
using Lab.Accounts.Application;
using Lab.Accounts.Infrastructure;
using Lab.Mongo;
using Lab.Postgres;
using Lab.Projections;
using Lab.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Npgsql;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// Leader election on the real lease table in Postgres, and the fence on the real checkpoint stores. Each test gets its own Postgres
/// database and its own Mongo database, so tests running in parallel never share a lease or a checkpoint.
/// </summary>
public sealed class LeaderElectionInfraTests
{
    private const string Admin = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(2);

    private static async Task<NpgsqlDataSource> NewDatabaseAsync()
    {
        var name = "lab_leader_" + Guid.NewGuid().ToString("N")[..10];
        await using var admin = NpgsqlDataSource.Create(Admin);
        await using var create = admin.CreateCommand($"CREATE DATABASE {name}");
        await create.ExecuteNonQueryAsync();
        return NpgsqlDataSource.Create($"Host=localhost;Username=lab;Password=lab;Database={name}");
    }

    private static LeaderElector Elector(ILeaseStore leases, string holder) =>
        new LeaderElection(
            leases, new LeadershipOptions("accounts", holder, Ttl, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(100)),
            TimeProvider.System, NullLoggerFactory.Instance).For(ProjectionHost.Role)!;

    private static async Task Until(Func<bool> condition, TimeSpan timeout, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(20);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task Follower_takes_the_postgres_lease_within_the_ttl_after_the_leader_dies()
    {
        await using var db = await NewDatabaseAsync();
        var shared = new PostgresLeaseStore(db);
        var dying = new KillableLeaseStore(new PostgresLeaseStore(db));
        var a = Elector(dying, "replica-a");
        var b = Elector(shared, "replica-b");
        using var stop = new CancellationTokenSource();
        var runA = a.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct), stop.Token);
        await Until(() => a.IsLeader, TimeSpan.FromSeconds(10), "replica a leads");
        var runB = b.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct), stop.Token);
        await Task.Delay(Ttl * 2);
        b.IsLeader.ShouldBeFalse();
        var first = a.Current!.Token;

        dying.Kill();
        var watch = Stopwatch.StartNew();
        await Until(() => b.IsLeader, Ttl * 3, "replica b takes over");

        watch.Elapsed.ShouldBeLessThan(Ttl + TimeSpan.FromSeconds(1));
        b.Current!.Token.ShouldBeGreaterThan(first);
        a.IsLeader.ShouldBeFalse();
        await stop.CancelAsync();
        await Task.WhenAll(runA, runB);
    }

    [RequiresInfraFact(5432)]
    public async Task Postgres_lease_token_only_grows_and_an_expired_holder_cannot_renew()
    {
        await using var db = await NewDatabaseAsync();
        var leases = new PostgresLeaseStore(db);

        var a = await leases.TryAcquireAsync("accounts/x", "a", TimeSpan.FromMilliseconds(500), default);
        (await leases.TryAcquireAsync("accounts/x", "b", Ttl, default)).ShouldBeNull();
        await Task.Delay(700);
        (await leases.RenewAsync(a!, Ttl, default)).ShouldBeFalse();
        var b = await leases.TryAcquireAsync("accounts/x", "b", Ttl, default);
        await leases.ReleaseAsync(a!, default);
        (await leases.TryAcquireAsync("accounts/x", "c", Ttl, default)).ShouldBeNull();
        await leases.ReleaseAsync(b!, default);
        var c = await leases.TryAcquireAsync("accounts/x", "c", Ttl, default);

        a!.Token.ShouldBe(1);
        b!.Token.ShouldBe(2);
        c!.Token.ShouldBe(3);
    }

    [RequiresInfraFact(5432)]
    public async Task A_paused_leader_wakes_up_after_losing_the_lease_and_postgres_refuses_its_analytics_write()
    {
        await using var db = await NewDatabaseAsync();
        var leases = new PostgresLeaseStore(db);
        var analytics = new PostgresTenantAnalyticsStore(db);
        const string projection = "accounts-analytics";
        var at = new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);
        AnalyticsMovement Deposit(long minor) => new("tenant-a", "BRL", "UTC", IsoWeek.Of(at, TimeZoneInfo.Utc), "deposit", minor, at);

        var old = await leases.TryAcquireAsync("accounts/projections", "replica-a", TimeSpan.FromMilliseconds(500), default);
        using (ProjectionFence.Enter(old!.Token))
        {
            await analytics.ApplyAsync(projection, 1, null, Deposit(1_000), default);
        }

        await Task.Delay(700);
        var next = await leases.TryAcquireAsync("accounts/projections", "replica-b", Ttl, default);
        next!.Token.ShouldBeGreaterThan(old.Token);
        using (ProjectionFence.Enter(next.Token))
        {
            (await analytics.GetCheckpointAsync(projection, default)).ShouldBe(1);
            await analytics.ApplyAsync(projection, 2, null, Deposit(2_000), default);
        }

        using (ProjectionFence.Enter(old.Token))
        {
            await Should.ThrowAsync<FencedWriteRejectedException>(() => analytics.ApplyAsync(projection, 3, null, Deposit(50_000), default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => analytics.ResetAsync(projection, default));
        }

        (await leases.RenewAsync(old, Ttl, default)).ShouldBeFalse();
        (await analytics.GetCheckpointAsync(projection, default)).ShouldBe(2);
        var cells = await analytics.ReadAsync("tenant-a", "BRL", "UTC", IsoWeek.Of(at, TimeZoneInfo.Utc).Start, IsoWeek.Of(at, TimeZoneInfo.Utc).Start, default);
        cells.Sum(c => c.TotalMinor).ShouldBe(3_000);
    }

    [RequiresInfraFact(5432, 27017)]
    public async Task A_paused_leader_cannot_overwrite_the_new_leaders_mongo_checkpoint_or_its_read_model()
    {
        await using var db = await NewDatabaseAsync();
        var leases = new PostgresLeaseStore(db);
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var database = "lab_leader_" + Guid.NewGuid().ToString("N")[..10];
        var store = new MongoReadModelStore<Counter>(client, database, "counters");
        var checkpoints = new MongoFencedCheckpoints(client.GetDatabase(database));
        const string projection = "counting";
        try
        {
            var old = await leases.TryAcquireAsync("accounts/projections", "replica-a", TimeSpan.FromMilliseconds(500), default);
            using (ProjectionFence.Enter(old!.Token))
            {
                (await store.GetCheckpointAsync(projection, default)).ShouldBeNull();
                await store.ApplyAsync(projection, 10, "total", c => new Counter("total", (c?.Total ?? 0) + 1), default);
            }

            await Task.Delay(700);
            var next = await leases.TryAcquireAsync("accounts/projections", "replica-b", Ttl, default);
            using (ProjectionFence.Enter(next!.Token))
            {
                (await store.GetCheckpointAsync(projection, default)).ShouldBe(10);
                await store.ApplyAsync(projection, 11, "total", c => new Counter("total", c!.Total + 1), default);
            }

            using (ProjectionFence.Enter(old.Token))
            {
                await Should.ThrowAsync<FencedWriteRejectedException>(() =>
                    store.ApplyAsync(projection, 11, "total", c => new Counter("total", c!.Total + 100), default));
                await Should.ThrowAsync<FencedWriteRejectedException>(() => store.CheckpointAsync(projection, 12, default));
                await Should.ThrowAsync<FencedWriteRejectedException>(() => store.GetCheckpointAsync(projection, default));
                await Should.ThrowAsync<FencedWriteRejectedException>(() => store.ResetAsync(projection, default));
            }

            (await store.GetAsync("total", default))!.Total.ShouldBe(2);
            (await store.GetCheckpointAsync(projection, default)).ShouldBe(11);
            (await checkpoints.FenceOfAsync(projection, default)).ShouldBe(next.Token);

            using (ProjectionFence.Enter(next.Token))
            {
                await store.ResetAsync(projection, default);
            }

            (await store.GetCheckpointAsync(projection, default)).ShouldBeNull();
            (await checkpoints.FenceOfAsync(projection, default)).ShouldBe(next.Token);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(5432, 27017)]
    public async Task Checkpoints_written_before_fencing_existed_are_read_and_claimed()
    {
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var database = "lab_leader_" + Guid.NewGuid().ToString("N")[..10];
        try
        {
            await client.GetDatabase(database).GetCollection<MongoDB.Bson.BsonDocument>("checkpoints")
                .InsertOneAsync(new MongoDB.Bson.BsonDocument { ["_id"] = "legacy", ["Position"] = 42L });
            var store = new MongoCheckpointStore(client, database);

            (await store.GetAsync("legacy", default)).ShouldBe(42);
            using (ProjectionFence.Enter(5))
            {
                (await store.GetAsync("legacy", default)).ShouldBe(42);
                await store.SaveAsync("legacy", 43, default);
            }

            using (ProjectionFence.Enter(4))
            {
                await Should.ThrowAsync<FencedWriteRejectedException>(() => store.SaveAsync("legacy", 44, default));
            }

            (await store.GetAsync("legacy", default)).ShouldBe(43);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task A_new_leader_that_only_read_the_postgres_checkpoints_already_fences_off_the_old_leader()
    {
        await using var db = await NewDatabaseAsync();
        var analytics = new PostgresTenantAnalyticsStore(db);
        var search = new PostgresStatementSearchStore(db);
        var at = new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);
        var account = new SearchAccount(Guid.NewGuid(), "tenant-a", Guid.NewGuid(), "simple");
        SearchLine Line(long revision, string merchant) =>
            new("tenant-a", account.AccountId, revision, "card-purchase", "card-purchase", 10m, at, null, merchant, null, null, "simple", merchant);

        using (ProjectionFence.Enter(1))
        {
            await analytics.ApplyAsync("analytics", 1, null, new AnalyticsMovement("tenant-a", "BRL", "UTC", IsoWeek.Of(at, TimeZoneInfo.Utc), "deposit", 1_000, at), default);
            await search.ApplyAsync("search", 1, account, Line(1, "padaria"), default);
        }

        using (ProjectionFence.Enter(2))
        {
            (await analytics.GetCheckpointAsync("analytics", default)).ShouldBe(1);
            (await search.GetCheckpointAsync("search", default)).ShouldBe(1);
        }

        using (ProjectionFence.Enter(1))
        {
            await Should.ThrowAsync<FencedWriteRejectedException>(() =>
                analytics.ApplyAsync("analytics", 2, null, new AnalyticsMovement("tenant-a", "BRL", "UTC", IsoWeek.Of(at, TimeZoneInfo.Utc), "deposit", 50_000, at), default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => search.ApplyAsync("search", 2, null, Line(2, "mercado"), default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => search.GetCheckpointAsync("search", default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => search.ResetAsync("search", default));
        }

        (await analytics.ReadAsync("tenant-a", "BRL", "UTC", IsoWeek.Of(at, TimeZoneInfo.Utc).Start, IsoWeek.Of(at, TimeZoneInfo.Utc).Start, default)).Sum(c => c.TotalMinor).ShouldBe(1_000);
        (await search.GetCheckpointAsync("search", default)).ShouldBe(1);
        await using var lines = db.CreateCommand("SELECT count(*) FROM statement_search_lines");
        (await lines.ExecuteScalarAsync()).ShouldBe(1L);
    }

    [RequiresInfraFact(5432, 27017)]
    public async Task A_new_leader_that_only_read_the_mongo_checkpoint_already_fences_off_the_old_leader()
    {
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var database = "lab_leader_" + Guid.NewGuid().ToString("N")[..10];
        var store = new MongoReadModelStore<Counter>(client, database, "counters");
        const string projection = "counting";
        try
        {
            using (ProjectionFence.Enter(1))
            {
                await store.ApplyAsync(projection, 10, "total", c => new Counter("total", (c?.Total ?? 0) + 1), default);
            }

            using (ProjectionFence.Enter(2))
            {
                (await store.GetCheckpointAsync(projection, default)).ShouldBe(10);
            }

            using (ProjectionFence.Enter(1))
            {
                await Should.ThrowAsync<FencedWriteRejectedException>(() =>
                    store.ApplyAsync(projection, 11, "total", c => new Counter("total", c!.Total + 100), default));
                await Should.ThrowAsync<FencedWriteRejectedException>(() => store.ResetAsync(projection, default));
            }

            (await store.GetAsync("total", default))!.Total.ShouldBe(1);
            (await store.GetCheckpointAsync(projection, default)).ShouldBe(10);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public void Leadership_connection_string_turns_election_on_for_every_accounts_role_and_rejects_a_renewal_that_outlives_the_lease()
    {
        static IServiceProvider Build(Dictionary<string, string?> settings)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddAccountsLeaderElection(configuration);
            services.AddProjectionHost(run: false);
            return services.BuildServiceProvider();
        }

        Build([]).GetRequiredService<LeaderElection>().Enabled.ShouldBeFalse();

        var on = Build(new() { ["Leadership:ConnectionString"] = "Host=localhost;Username=lab;Password=lab;Database=lab", ["Leadership:TtlSeconds"] = "6" });
        var election = on.GetRequiredService<LeaderElection>();
        election.Enabled.ShouldBeTrue();
        election.Options.Scope.ShouldBe("accounts");
        election.Options.Ttl.ShouldBe(TimeSpan.FromSeconds(6));
        election.For(ProjectionHost.Role)!.Resource.ShouldBe("accounts/projections");
        election.For(HotAccountSweeper.Role)!.Resource.ShouldBe("accounts/hot-account-sweeper");
        election.For(StatementExportWorker.Role)!.Resource.ShouldBe("accounts/statement-exports");

        Should.Throw<InvalidOperationException>(() => Build(new()
        {
            ["Leadership:ConnectionString"] = "Host=localhost;Username=lab;Password=lab;Database=lab",
            ["Leadership:TtlSeconds"] = "5",
            ["Leadership:RenewSeconds"] = "4",
        }));
    }

    public sealed record Counter(string Id, long Total);

    private sealed class KillableLeaseStore(ILeaseStore inner) : ILeaseStore
    {
        private volatile bool _dead;

        public void Kill() => _dead = true;

        public Task<LeaseGrant?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct) =>
            _dead ? throw new TimeoutException("dead") : inner.TryAcquireAsync(resource, holder, ttl, ct);

        public Task<bool> RenewAsync(LeaseGrant grant, TimeSpan ttl, CancellationToken ct) =>
            _dead ? throw new TimeoutException("dead") : inner.RenewAsync(grant, ttl, ct);

        public Task ReleaseAsync(LeaseGrant grant, CancellationToken ct) =>
            _dead ? throw new TimeoutException("dead") : inner.ReleaseAsync(grant, ct);
    }
}
