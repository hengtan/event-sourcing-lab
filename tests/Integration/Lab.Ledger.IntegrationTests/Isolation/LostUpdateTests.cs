using System.Data;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// Lost update: two transactions read the same balance, each computes a new value in the application and writes it back, and the second
/// write silently erases the first. It is an Isolation failure (the I in ACID): each transaction acted as if it were alone.
/// </summary>
[Collection(IsolationRaces.Name)]
public sealed class LostUpdateTests : SchemaTest
{
    protected override string Prefix => "iso_lost";

    protected override string Tables => """
        CREATE TABLE wallet (id int PRIMARY KEY, balance bigint NOT NULL);
        INSERT INTO wallet VALUES (1, 100_00);
        """;

    private const string Read = "SELECT balance FROM wallet WHERE id = 1";
    private const string ReadForUpdate = "SELECT balance FROM wallet WHERE id = 1 FOR UPDATE";
    private const string Write = "UPDATE wallet SET balance = $1 WHERE id = 1";

    private Task<long> Balance() => Db.ScalarAsync<long>(Read);

    [RequiresInfraFact(5432)]
    public async Task Under_read_committed_a_read_modify_write_loses_the_first_spend()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);
        await using var second = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        var seenByFirst = await first.ScalarAsync<long>(Read);
        var seenBySecond = await second.ScalarAsync<long>(Read);
        await first.ExecuteAsync(Write, seenByFirst - 30_00);
        await first.CommitAsync();
        await second.ExecuteAsync(Write, seenBySecond - 50_00);
        await second.CommitAsync();

        (await Balance()).ShouldBe(50_00, "both spends committed, yet only the second one is in the balance; 30.00 vanished");
    }

    [RequiresInfraFact(5432)]
    public async Task Under_repeatable_read_the_second_writer_is_aborted_with_40001_and_a_retry_books_both_spends()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.RepeatableRead);
        await using (var second = await Tx.BeginAsync(Db.Data, IsolationLevel.RepeatableRead))
        {
            var seenByFirst = await first.ScalarAsync<long>(Read);
            var seenBySecond = await second.ScalarAsync<long>(Read);
            await first.ExecuteAsync(Write, seenByFirst - 30_00);
            await first.CommitAsync();

            var refused = await Should.ThrowAsync<PostgresException>(() => second.ExecuteAsync(Write, seenBySecond - 50_00));
            refused.SqlState.ShouldBe(PostgresErrorCodes.SerializationFailure);
        }

        await using (var retry = await Tx.BeginAsync(Db.Data, IsolationLevel.RepeatableRead))
        {
            var fresh = await retry.ScalarAsync<long>(Read);
            await retry.ExecuteAsync(Write, fresh - 50_00);
            await retry.CommitAsync();
        }

        (await Balance()).ShouldBe(20_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Select_for_update_makes_the_second_reader_wait_and_then_read_the_committed_balance()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);
        await using var second = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        var seenByFirst = await first.ScalarAsync<long>(ReadForUpdate);
        var secondRead = second.ScalarAsync<long>(ReadForUpdate);
        await ShouldStayBlockedAsync(secondRead);
        await first.ExecuteAsync(Write, seenByFirst - 30_00);
        await first.CommitAsync();

        var seenBySecond = await secondRead;
        seenBySecond.ShouldBe(70_00);
        await second.ExecuteAsync(Write, seenBySecond - 50_00);
        await second.CommitAsync();

        (await Balance()).ShouldBe(20_00);
    }

    [RequiresInfraFact(5432)]
    public async Task An_atomic_relative_update_needs_no_read_at_all_and_keeps_both_spends()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);
        await using var second = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        await first.ExecuteAsync("UPDATE wallet SET balance = balance - $1 WHERE id = 1", 30_00L);
        var secondWrite = second.ExecuteAsync("UPDATE wallet SET balance = balance - $1 WHERE id = 1", 50_00L);
        await ShouldStayBlockedAsync(secondWrite);
        await first.CommitAsync();
        await secondWrite;
        await second.CommitAsync();

        (await Balance()).ShouldBe(20_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Fifty_concurrent_spends_through_serializable_with_retry_all_land()
    {
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => SerializableRetry.RunAsync(Db.Data, async tx =>
        {
            var seen = await tx.ScalarAsync<long>(Read);
            await tx.ExecuteAsync(Write, seen - 1_00);
            return seen;
        })));

        (await Balance()).ShouldBe(50_00);
        outcomes.Sum(o => o.Attempts).ShouldBeGreaterThanOrEqualTo(50);
    }
}
