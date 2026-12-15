using System.Data;
using Lab.TestSupport;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// Non-repeatable read and phantom: one transaction reads the same thing twice and gets two answers, because another transaction committed
/// in between. Read Committed takes a new snapshot per statement; Repeatable Read keeps one snapshot for the whole transaction.
/// </summary>
[Collection(IsolationRaces.Name)]
public sealed class ReadAnomalyTests : SchemaTest
{
    protected override string Prefix => "iso_read";

    protected override string Tables => """
        CREATE TABLE wallet (id int PRIMARY KEY, balance bigint NOT NULL);
        CREATE TABLE hold (id serial PRIMARY KEY, wallet_id int NOT NULL, amount bigint NOT NULL CHECK (amount > 0));
        INSERT INTO wallet VALUES (1, 100_00);
        """;

    private const string Read = "SELECT balance FROM wallet WHERE id = 1";
    private const string CountHolds = "SELECT COUNT(*) FROM hold WHERE wallet_id = 1";

    private async Task SpendElsewhere()
    {
        await using var other = await Tx.BeginAsync(Db.Data);
        await other.ExecuteAsync("UPDATE wallet SET balance = balance - 60_00 WHERE id = 1");
        await other.ExecuteAsync("INSERT INTO hold (wallet_id, amount) VALUES (1, 60_00)");
        await other.CommitAsync();
    }

    [RequiresInfraFact(5432)]
    public async Task Under_read_committed_the_same_read_twice_returns_two_different_balances_and_a_phantom_row()
    {
        await using var report = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        var before = await report.ScalarAsync<long>(Read);
        var holdsBefore = await report.ScalarAsync<long>(CountHolds);
        await SpendElsewhere();
        var after = await report.ScalarAsync<long>(Read);
        var holdsAfter = await report.ScalarAsync<long>(CountHolds);

        before.ShouldBe(100_00);
        after.ShouldBe(40_00);
        holdsBefore.ShouldBe(0);
        holdsAfter.ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Under_repeatable_read_the_transaction_keeps_reading_its_first_snapshot()
    {
        await using var report = await Tx.BeginAsync(Db.Data, IsolationLevel.RepeatableRead);

        var before = await report.ScalarAsync<long>(Read);
        var holdsBefore = await report.ScalarAsync<long>(CountHolds);
        await SpendElsewhere();
        var after = await report.ScalarAsync<long>(Read);
        var holdsAfter = await report.ScalarAsync<long>(CountHolds);
        await report.CommitAsync();

        after.ShouldBe(before);
        holdsAfter.ShouldBe(holdsBefore);
        (await Db.ScalarAsync<long>(Read)).ShouldBe(40_00, "the snapshot is per transaction; the committed spend is there for anyone who looks again");
    }

    [RequiresInfraFact(5432)]
    public async Task A_snapshot_is_taken_at_the_first_statement_not_at_begin()
    {
        await using var report = await Tx.BeginAsync(Db.Data, IsolationLevel.RepeatableRead);

        await SpendElsewhere();
        var first = await report.ScalarAsync<long>(Read);

        first.ShouldBe(40_00);
    }
}
