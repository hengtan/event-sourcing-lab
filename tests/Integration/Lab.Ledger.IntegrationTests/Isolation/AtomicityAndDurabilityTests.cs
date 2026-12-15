using Lab.TestSupport;
using Npgsql;
using NpgsqlTypes;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// Atomicity (all or nothing) and Durability (a commit that returned survives). Nothing here cuts the power: killing a server backend
/// shows what a crashed client session leaves behind, and the WAL positions show when a commit is flushed, which is what survives a crash.
/// </summary>
[Collection(IsolationRaces.Name)]
public sealed class AtomicityAndDurabilityTests : SchemaTest
{
    protected override string Prefix => "iso_acid";

    protected override string Tables => """
        CREATE TABLE payment (id int PRIMARY KEY, amount_minor bigint NOT NULL CONSTRAINT positive_amount CHECK (amount_minor > 0));
        """;

    private Task<long> Count(int id) => Db.ScalarAsync<long>($"SELECT COUNT(*) FROM payment WHERE id = {id}");

    private async Task Terminate(int pid)
    {
        await using var kill = Db.Data.CreateCommand("SELECT pg_terminate_backend($1)");
        kill.Parameters.AddWithValue(pid);
        ((bool)(await kill.ExecuteScalarAsync())!).ShouldBeTrue();
        await using var gone = Db.Data.CreateCommand("SELECT COUNT(*) FROM pg_stat_activity WHERE pid = $1");
        gone.Parameters.AddWithValue(pid);
        await Eventually.Satisfies(async () => (long)(await gone.ExecuteScalarAsync())!, count => count == 0, TimeSpan.FromSeconds(5));
    }

    private async Task<NpgsqlLogSequenceNumber> FlushedLsn() => await Db.ScalarAsync<NpgsqlLogSequenceNumber>("SELECT pg_current_wal_flush_lsn()");

    [RequiresInfraFact(5432)]
    public async Task A_failing_statement_takes_the_earlier_statements_of_its_transaction_with_it()
    {
        await using var tx = await Tx.BeginAsync(Db.Data);
        await tx.ExecuteAsync("INSERT INTO payment VALUES (1, 10_00)");

        var refused = await Should.ThrowAsync<PostgresException>(() => tx.ExecuteAsync("INSERT INTO payment VALUES (2, -5_00)"));
        refused.ConstraintName.ShouldBe("positive_amount");
        await tx.CommitAsync();

        (await Count(1)).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task A_session_killed_before_commit_leaves_nothing_and_one_killed_after_commit_loses_nothing()
    {
        await using var victims = Db.Unpooled();
        await using (var committed = await Tx.BeginAsync(victims))
        {
            var pid = await committed.ScalarAsync<int>("SELECT pg_backend_pid()");
            await committed.ExecuteAsync("INSERT INTO payment VALUES (10, 20_00)");
            await committed.CommitAsync();
            await Terminate(pid);
        }

        await using (var open = await Tx.BeginAsync(victims))
        {
            await open.ExecuteAsync("INSERT INTO payment VALUES (11, 30_00)");
            await Terminate(await open.ScalarAsync<int>("SELECT pg_backend_pid()"));
            await Should.ThrowAsync<Exception>(open.CommitAsync);
        }

        (await Count(10)).ShouldBe(1);
        (await Count(11)).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task The_lab_database_runs_with_fsync_full_page_writes_and_synchronous_commit_on()
    {
        (await Db.ScalarAsync<string>("SHOW fsync")).ShouldBe("on");
        (await Db.ScalarAsync<string>("SHOW full_page_writes")).ShouldBe("on");
        (await Db.ScalarAsync<string>("SHOW synchronous_commit")).ShouldBe("on");
    }

    [RequiresInfraFact(5432)]
    public async Task With_synchronous_commit_on_the_wal_is_flushed_past_the_write_before_commit_returns()
    {
        await using var tx = await Tx.BeginAsync(Db.Data);
        await tx.ExecuteAsync("INSERT INTO payment VALUES (20, 40_00)");
        var written = await tx.ScalarAsync<NpgsqlLogSequenceNumber>("SELECT pg_current_wal_insert_lsn()");

        await tx.CommitAsync();

        (await FlushedLsn()).ShouldBeGreaterThanOrEqualTo(written);
    }

    [RequiresInfraFact(5432)]
    public async Task With_synchronous_commit_off_the_setting_lasts_one_transaction_and_the_flush_catches_up_with_the_write()
    {
        await using var tx = await Tx.BeginAsync(Db.Data);
        await tx.ExecuteAsync("SET LOCAL synchronous_commit = off");
        (await tx.ScalarAsync<string>("SHOW synchronous_commit")).ShouldBe("off");
        await tx.ExecuteAsync("INSERT INTO payment VALUES (30, 50_00)");
        var written = await tx.ScalarAsync<NpgsqlLogSequenceNumber>("SELECT pg_current_wal_insert_lsn()");

        await tx.CommitAsync();

        (await Count(30)).ShouldBe(1, "an asynchronous commit is visible at once; what it gives up is the promise to survive a crash in the next moments");
        (await Db.ScalarAsync<string>("SHOW synchronous_commit")).ShouldBe("on", "SET LOCAL ends with its transaction");
        await Eventually.Satisfies(FlushedLsn, flushed => flushed >= written, TimeSpan.FromSeconds(5));
    }
}
