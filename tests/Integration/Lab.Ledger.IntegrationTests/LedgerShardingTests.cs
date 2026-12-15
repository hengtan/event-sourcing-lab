using System.Collections.Concurrent;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Tenancy;
using Lab.TestSupport;
using Npgsql;
using Xunit.Abstractions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Tenant sharding against a real Postgres, with each shard its own database and the directory in a third one. A tenant moves between
/// shards while it keeps writing, and the move must lose nothing, copy nothing twice, keep every read correct and flip only from the
/// directory version it read.
/// </summary>
public sealed class LedgerShardingTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private static readonly string[] Names = ["control", "s1", "s2"];
    private static readonly ConsistentHashRing Ring = new(["s1", "s2"]);

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<NpgsqlDataSource> _sources = [];
    private readonly Dictionary<string, PostgresJournalStore> _shards = new(StringComparer.Ordinal);
    private PostgresTenantShardDirectory _directory = null!;

    private string Connection(string name) => new NpgsqlConnectionStringBuilder(Admin) { Database = $"lshard_{name}_{_suffix}" }.ConnectionString;

    private NpgsqlDataSource Source(string name)
    {
        var source = NpgsqlDataSource.Create(Connection(name));
        _sources.Add(source);
        return source;
    }

    public async Task InitializeAsync()
    {
        if (!RequiresInfraFactAttribute.IsReachable(5432))
        {
            return;
        }

        await using (var admin = NpgsqlDataSource.Create(Admin))
        {
            foreach (var name in Names)
            {
                await using var create = admin.CreateCommand($"CREATE DATABASE \"lshard_{name}_{_suffix}\"");
                await create.ExecuteNonQueryAsync();
            }
        }

        var control = Source("control");
        await PostgresTenantShardDirectory.EnsureAsync(control, default);
        _directory = new PostgresTenantShardDirectory(control);
        foreach (var shard in Ring.Shards)
        {
            var source = Source(shard);
            await PostgresJournalStore.EnsureAsync(source, default);
            _shards[shard] = new PostgresJournalStore(source);
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var source in _sources)
        {
            await source.DisposeAsync();
        }

        if (!RequiresInfraFactAttribute.IsReachable(5432))
        {
            return;
        }

        NpgsqlConnection.ClearAllPools();
        await using var admin = NpgsqlDataSource.Create(Admin);
        foreach (var name in Names)
        {
            await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"lshard_{name}_{_suffix}\" WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private CellRoutedJournalStore Book() =>
        new(new TenantShardRouter(Ring, _directory, _shards.Keys), _shards.ToDictionary(s => s.Key, s => (IJournalStore)s.Value), _shards.Keys.ToDictionary(k => k, _ => 16));

    private OnlineTenantMigration Migration(OnlineMigrationOptions? options = null) => new(_shards, Ring, _directory, options);

    private static string TenantOn(string shard) => Enumerable.Range(0, 1000).Select(i => $"shard{i}").First(t => Ring.ShardFor(t) == shard);

    private static Guid Customer(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static Journal Fund(string tenant, int customer, long amount, string reference) =>
        Journal.Create(reference, tenant, "GBP", "fund", DateTimeOffset.UtcNow, [
            new Posting(AccountCode.Clearing(tenant, "GBP"), -amount),
            new Posting(AccountCode.Wallet(tenant, Customer(customer), "GBP"), amount),
        ]).Value;

    private static long Wallets(IReadOnlyDictionary<string, long> balances) => balances.Where(b => b.Key.Contains(":wallet:", StringComparison.Ordinal)).Sum(b => b.Value);

    [RequiresInfraFact(5432)]
    public async Task A_tenant_moves_online_under_concurrent_writes_without_losing_or_duplicating_a_journal_and_reads_stay_correct()
    {
        var tenant = TenantOn("s1");
        var book = Book();
        var acked = new ConcurrentDictionary<string, long>();
        long ackedMinor = 0;
        var refusedWhileFrozen = 0;
        var migrationStarted = new TaskCompletionSource();
        var migrationFinished = new TaskCompletionSource();

        async Task Writer(int writer)
        {
            var after = 0;
            for (var i = 0; i < 150 || after < 20; i++)
            {
                if (migrationFinished.Task.IsCompleted)
                {
                    after++;
                }

                var amount = 1 + ((writer * 31) + i) % 7;
                var journal = Fund(tenant, writer, amount, $"w{writer}-{i}");
                while (true)
                {
                    var result = await book.PostAsync(journal, default);
                    if (result.IsSuccess)
                    {
                        acked[journal.Reference] = amount;
                        Interlocked.Add(ref ackedMinor, amount);
                        break;
                    }

                    result.Error.Code.ShouldBe(CellErrors.MigratingCode);
                    Interlocked.Increment(ref refusedWhileFrozen);
                    await Task.Delay(2);
                }

                if (writer == 0 && i == 40)
                {
                    migrationStarted.TrySetResult();
                }
            }
        }

        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() => Writer(w))).ToList();
        var allWritten = Task.WhenAll(writers);

        var reads = 0;
        var reader = Task.Run(async () =>
        {
            long lastSeen = 0;
            while (!allWritten.IsCompleted)
            {
                var floor = Interlocked.Read(ref ackedMinor);
                var balances = await book.BalancesAsync(tenant, default);
                balances.Values.Sum().ShouldBe(0, "every read sees a zero trial balance");
                var wallets = Wallets(balances);
                wallets.ShouldBeGreaterThanOrEqualTo(floor, "a read sees every write acknowledged before it started");
                wallets.ShouldBeGreaterThanOrEqualTo(lastSeen, "reads never go back in time");
                lastSeen = wallets;
                reads++;
            }
        });

        await migrationStarted.Task;
        var report = await Migration(new OnlineMigrationOptions { BatchSize = 25, FreezeWhenBehindAtMost = 5 }).RunAsync(tenant, "s2", default);
        migrationFinished.SetResult();
        await allWritten;
        await reader;

        foreach (var line in report.Log)
        {
            output.WriteLine(line);
        }

        output.WriteLine($"rounds={report.Rounds} open={report.CopiedWhileOpen} frozen={report.CopiedWhileFrozen} late={report.LateCommitsRecovered} " +
                         $"freeze={report.Frozen.TotalMilliseconds:F0}ms refusedWhileFrozen={refusedWhileFrozen} reads={reads}");

        report.Outcome.ShouldBe(MigrationOutcome.Moved, report.Reason);
        report.CopiedWhileOpen.ShouldBeGreaterThan(0);
        report.Entry!.Shard.ShouldBe("s2");
        report.Entry.State.ShouldBe(ShardEntryState.Active);
        reads.ShouldBeGreaterThan(0);

        var target = await _shards["s2"].ExportAsync(tenant, default);
        target.Count.ShouldBe(acked.Count);
        target.Select(j => j.Reference).Distinct().Count().ShouldBe(acked.Count);
        target.Count.ShouldBeGreaterThan(report.CopiedWhileOpen + report.CopiedWhileFrozen, "writes went on after the switch, straight to the target");
        target.Select(j => j.Reference).Order().ShouldBe(acked.Keys.Order());
        Wallets(await _shards["s2"].BalancesAsync(tenant, default)).ShouldBe(acked.Values.Sum());

        var source = await _shards["s1"].ChecksumAsync(tenant, default);
        var moved = await _shards["s2"].ChecksumAsync(tenant, default);
        source.Journals.ShouldBe(report.CopiedWhileOpen + report.CopiedWhileFrozen, "the source took no write after the freeze");
        source.Journals.ShouldBeLessThan(moved.Journals);
        moved.TrialBalanceIsZero.ShouldBeTrue();
        moved.BalancesMatchLines.ShouldBeTrue();
        (await _shards["s1"].FenceOfAsync(tenant, default))!.State.ShouldBe(FenceState.Moved);
        (await _shards["s2"].FenceOfAsync(tenant, default)).ShouldBeNull();
    }

    [RequiresInfraFact(5432)]
    public async Task A_journal_that_commits_late_below_a_sequence_already_copied_is_found_by_ids_under_the_freeze()
    {
        var tenant = TenantOn("s1");
        var book = Book();
        (await book.PostAsync(Fund(tenant, 1, 100, "first"), default)).IsSuccess.ShouldBeTrue();

        var late = Journal.Create("late", tenant, "EUR", "fund", DateTimeOffset.UtcNow, [
            new Posting(AccountCode.Clearing(tenant, "EUR"), -40),
            new Posting(AccountCode.Wallet(tenant, Customer(1), "EUR"), 40),
        ]).Value;
        await using var connection = await _sources[1].OpenConnectionAsync();
        await using var open = await connection.BeginTransactionAsync();
        await Exec(connection, open, "INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, 'late', @t, 'EUR', 'fund', now())",
            ("id", late.Id), ("t", tenant));
        await Exec(connection, open, "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@id, 0, @a, -40), (@id, 1, @b, 40)",
            ("id", late.Id), ("a", late.Postings[0].Account), ("b", late.Postings[1].Account));
        await Exec(connection, open, "INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, -40), (@b, @t, 40)",
            ("a", late.Postings[0].Account), ("b", late.Postings[1].Account), ("t", tenant));

        (await book.PostAsync(Fund(tenant, 2, 7, "after"), default)).IsSuccess.ShouldBeTrue();

        var report = await Migration(new OnlineMigrationOptions
        {
            AfterStep = async (step, ct) =>
            {
                if (step == "round")
                {
                    await open.CommitAsync(ct);
                }
            },
        }).RunAsync(tenant, "s2", default);

        foreach (var line in report.Log)
        {
            output.WriteLine(line);
        }

        report.Outcome.ShouldBe(MigrationOutcome.Moved, report.Reason);
        report.CopiedWhileOpen.ShouldBe(2);
        report.LateCommitsRecovered.ShouldBe(1);
        (await _shards["s2"].ExportAsync(tenant, default)).Select(j => j.Reference).Order().ShouldBe(["after", "first", "late"]);
        Wallets(await _shards["s2"].BalancesAsync(tenant, default)).ShouldBe(147);
    }

    [RequiresInfraFact(5432)]
    public async Task A_directory_change_during_the_copy_stops_the_move_before_anything_is_frozen()
    {
        var tenant = TenantOn("s1");
        var book = Book();
        (await book.PostAsync(Fund(tenant, 1, 100, "first"), default)).IsSuccess.ShouldBeTrue();

        var report = await Migration(new OnlineMigrationOptions
        {
            AfterStep = async (step, ct) =>
            {
                if (step == "round")
                {
                    var current = await _directory.FindAsync(tenant, ct);
                    (await _directory.CompareAndSetAsync(tenant, current!.Version, "s1", ShardEntryState.Active, null, "operator", ct)).ShouldNotBeNull();
                }
            },
        }).RunAsync(tenant, "s2", default);

        report.Outcome.ShouldBe(MigrationOutcome.Refused);
        report.Reason!.ShouldContain("changed during the copy");
        (await _shards["s1"].FenceOfAsync(tenant, default)).ShouldBeNull();
        (await book.PostAsync(Fund(tenant, 1, 5, "still-open"), default)).IsSuccess.ShouldBeTrue();
        (await _shards["s1"].ExportAsync(tenant, default)).Count.ShouldBe(2);
    }

    [RequiresInfraFact(5432)]
    public async Task A_target_that_holds_a_journal_the_source_lacks_aborts_the_move_and_the_tenant_stays_on_the_source()
    {
        var tenant = TenantOn("s1");
        var book = Book();
        (await book.PostAsync(Fund(tenant, 1, 100, "first"), default)).IsSuccess.ShouldBeTrue();

        var report = await Migration(new OnlineMigrationOptions
        {
            AfterStep = async (step, ct) =>
            {
                if (step == "frozen")
                {
                    (await _shards["s2"].ImportAsync(tenant, [Fund(tenant, 9, 3, "stray")], ct)).IsSuccess.ShouldBeTrue();
                }
            },
        }).RunAsync(tenant, "s2", default);

        report.Outcome.ShouldBe(MigrationOutcome.Aborted);
        report.Reason!.ShouldContain("does not have");
        var entry = await _directory.FindAsync(tenant, default);
        entry!.Shard.ShouldBe("s1");
        entry.State.ShouldBe(ShardEntryState.Active);
        (await _shards["s1"].FenceOfAsync(tenant, default)).ShouldBeNull();
        (await book.PostAsync(Fund(tenant, 1, 5, "after-abort"), default)).IsSuccess.ShouldBeTrue();
        (await book.BalanceAsync(AccountCode.Clearing(tenant, "GBP"), default)).ShouldBe(-105);
    }

    [RequiresInfraFact(5432)]
    public Task A_move_that_crashes_during_the_copy_is_finished_by_running_it_again() => CrashThenResume("round");

    [RequiresInfraFact(5432)]
    public Task A_move_that_crashes_under_the_freeze_is_finished_by_running_it_again() => CrashThenResume("frozen");

    private async Task CrashThenResume(string crashAfter)
    {
        var tenant = TenantOn("s1");
        var book = Book();
        (await book.PostAsync(Fund(tenant, 1, 100, "first"), default)).IsSuccess.ShouldBeTrue();
        (await book.PostAsync(Fund(tenant, 2, 30, "second"), default)).IsSuccess.ShouldBeTrue();

        await Should.ThrowAsync<InvalidOperationException>(() => Migration(new OnlineMigrationOptions
        {
            AfterStep = (step, _) => step == crashAfter ? throw new InvalidOperationException("crash") : Task.CompletedTask,
        }).RunAsync(tenant, "s2", default));

        var stuck = await _directory.FindAsync(tenant, default);
        stuck!.Target.ShouldBe("s2");
        var report = await Migration().RunAsync(tenant, "s2", default);

        report.Outcome.ShouldBe(MigrationOutcome.Moved, report.Reason);
        (await _shards["s2"].ChecksumAsync(tenant, default)).Digest.ShouldBe((await _shards["s1"].ChecksumAsync(tenant, default)).Digest);
        (await book.PostAsync(Fund(tenant, 1, 5, "after"), default)).IsSuccess.ShouldBeTrue();
        Wallets(await _shards["s2"].BalancesAsync(tenant, default)).ShouldBe(135);
    }

    [RequiresInfraFact(5432)]
    public Task A_second_run_that_finishes_a_frozen_move_is_not_undone_by_the_first_when_it_finds_nothing_new() =>
        SecondRunFinishesWhileTheFirstIsFrozen(writeAfterTheSwitch: false);

    [RequiresInfraFact(5432)]
    public Task A_second_run_that_finishes_a_frozen_move_is_not_undone_by_the_first_when_it_aborts() =>
        SecondRunFinishesWhileTheFirstIsFrozen(writeAfterTheSwitch: true);

    private async Task SecondRunFinishesWhileTheFirstIsFrozen(bool writeAfterTheSwitch)
    {
        var tenant = TenantOn("s1");
        var book = Book();
        (await book.PostAsync(Fund(tenant, 1, 100, "first"), default)).IsSuccess.ShouldBeTrue();
        OnlineMigrationReport? second = null;

        var first = await Migration(new OnlineMigrationOptions
        {
            AfterStep = async (step, ct) =>
            {
                if (step != "frozen")
                {
                    return;
                }

                second = await Migration().RunAsync(tenant, "s2", ct);
                if (writeAfterTheSwitch)
                {
                    (await book.PostAsync(Fund(tenant, 2, 7, "on-target"), ct)).IsSuccess.ShouldBeTrue();
                }
            },
        }).RunAsync(tenant, "s2", default);

        foreach (var line in first.Log)
        {
            output.WriteLine(line);
        }

        second!.Outcome.ShouldBe(MigrationOutcome.Moved, second.Reason);
        first.Outcome.ShouldNotBe(MigrationOutcome.Moved);
        var entry = await _directory.FindAsync(tenant, default);
        entry!.Shard.ShouldBe("s2");
        entry.State.ShouldBe(ShardEntryState.Active);
        (await _shards["s2"].FenceOfAsync(tenant, default)).ShouldBeNull("the first run must not freeze the shard the tenant now lives on");
        (await _shards["s1"].FenceOfAsync(tenant, default))!.State.ShouldBe(FenceState.Moved, "the first run must not lift the fence of the shard the tenant left");
        (await book.PostAsync(Fund(tenant, 1, 5, "after"), default)).IsSuccess.ShouldBeTrue();
        Wallets(await _shards["s2"].BalancesAsync(tenant, default)).ShouldBe(writeAfterTheSwitch ? 112 : 105);
    }

    [RequiresInfraFact(5432)]
    public async Task A_whale_moves_to_a_dedicated_shard_that_the_ring_never_gives_to_anyone_else()
    {
        var shards = new Dictionary<string, PostgresJournalStore> { ["s1"] = _shards["s1"], ["whale-1"] = _shards["s2"] };
        var ring = new ConsistentHashRing(["s1"]);
        var whale = "whale";
        var router = new TenantShardRouter(ring, _directory, shards.Keys);
        var book = new CellRoutedJournalStore(router, shards.ToDictionary(s => s.Key, s => (IJournalStore)s.Value), shards.Keys.ToDictionary(k => k, _ => 4));
        (await book.PostAsync(Fund(whale, 1, 50, "before"), default)).IsSuccess.ShouldBeTrue();

        var report = await new OnlineTenantMigration(shards, ring, _directory).RunAsync(whale, "whale-1", default);

        report.Outcome.ShouldBe(MigrationOutcome.Moved, report.Reason);
        (await router.ResolveAsync(whale, default))!.Cell.ShouldBe("whale-1");
        (await router.ResolveAsync("someone-else", default))!.Cell.ShouldBe("s1");
        (await book.PostAsync(Fund(whale, 1, 25, "after"), default)).IsSuccess.ShouldBeTrue();
        Wallets(await _shards["s2"].BalancesAsync(whale, default)).ShouldBe(75);
    }

    [RequiresInfraFact(5432)]
    public async Task Only_one_of_many_concurrent_directory_writers_from_the_same_version_wins()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            _directory.CompareAndSetAsync("acme", 0, i % 2 == 0 ? "s1" : "s2", ShardEntryState.Active, null, $"pin-{i}", default)));

        attempts.Count(a => a is not null).ShouldBe(1);
        var winner = attempts.Single(a => a is not null)!;
        (await _directory.FindAsync("acme", default))!.ShouldBe(winner);

        var next = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            _directory.CompareAndSetAsync("acme", winner.Version, "s2", ShardEntryState.Copying, "s1", $"move-{i}", default)));
        next.Count(a => a is not null).ShouldBe(1);
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
