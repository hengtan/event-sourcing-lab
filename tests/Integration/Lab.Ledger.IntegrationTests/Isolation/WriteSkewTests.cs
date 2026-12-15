using System.Data;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// Write skew: the rule "the holds on a wallet never add up to more than its balance" spans several rows. Two transactions each check the
/// rule, each inserts a different hold, and neither touches a row the other wrote, so no row lock ever conflicts. The cause is an Isolation
/// gap; what breaks is Consistency (the C in ACID), the invariant the application promised to keep.
/// </summary>
[Collection(IsolationRaces.Name)]
public sealed class WriteSkewTests : SchemaTest
{
    protected override string Prefix => "iso_skew";

    protected override string Tables => """
        CREATE TABLE wallet (id int PRIMARY KEY, balance bigint NOT NULL);
        CREATE TABLE hold (id serial PRIMARY KEY, wallet_id int NOT NULL REFERENCES wallet (id), amount bigint NOT NULL CHECK (amount > 0));
        INSERT INTO wallet VALUES (1, 100_00);
        """;

    private const string Available = "SELECT w.balance - COALESCE((SELECT SUM(amount) FROM hold h WHERE h.wallet_id = w.id), 0)::bigint FROM wallet w WHERE w.id = 1";
    private const string Place = "INSERT INTO hold (wallet_id, amount) VALUES (1, $1)";

    private Task<long> Held() => Db.ScalarAsync<long>("SELECT COALESCE(SUM(amount), 0)::bigint FROM hold WHERE wallet_id = 1");

    private static async Task<bool> TryPlace(Tx tx, long amount, bool lockWalletFirst = false)
    {
        if (lockWalletFirst)
        {
            await tx.ExecuteAsync("SELECT 1 FROM wallet WHERE id = 1 FOR UPDATE");
        }

        if (await tx.ScalarAsync<long>(Available) < amount)
        {
            return false;
        }

        await tx.ExecuteAsync(Place, amount);
        return true;
    }

    [RequiresPostgresTheory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    public async Task Two_holds_that_each_fit_alone_both_commit_and_overcommit_the_wallet(IsolationLevel level)
    {
        await using var first = await Tx.BeginAsync(Db.Data, level);
        await using var second = await Tx.BeginAsync(Db.Data, level);

        (await first.ScalarAsync<long>(Available)).ShouldBe(100_00);
        (await second.ScalarAsync<long>(Available)).ShouldBe(100_00);
        await first.ExecuteAsync(Place, 70_00L);
        await second.ExecuteAsync(Place, 60_00L);
        await first.CommitAsync();
        await second.CommitAsync();

        (await Held()).ShouldBe(130_00, $"{level} let both holds through, so 130.00 is held against a 100.00 balance");
    }

    [RequiresInfraFact(5432)]
    public async Task Serializable_aborts_one_of_the_two_with_40001()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.Serializable);
        await using var second = await Tx.BeginAsync(Db.Data, IsolationLevel.Serializable);

        (await first.ScalarAsync<long>(Available)).ShouldBe(100_00);
        (await second.ScalarAsync<long>(Available)).ShouldBe(100_00);
        await first.ExecuteAsync(Place, 70_00L);
        await second.ExecuteAsync(Place, 60_00L);
        await first.CommitAsync();
        var refused = await Should.ThrowAsync<PostgresException>(second.CommitAsync);

        refused.SqlState.ShouldBe(PostgresErrorCodes.SerializationFailure);
        (await Held()).ShouldBe(70_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Serializable_with_retry_rereads_after_the_abort_and_refuses_the_hold_that_no_longer_fits()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.Serializable);
        (await first.ScalarAsync<long>(Available)).ShouldBe(100_00);
        var seenOnEachAttempt = new List<long>();

        var retried = await SerializableRetry.RunAsync(Db.Data, async tx =>
        {
            var available = await tx.ScalarAsync<long>(Available);
            seenOnEachAttempt.Add(available);
            if (seenOnEachAttempt.Count == 1)
            {
                await first.ExecuteAsync(Place, 70_00L);
                await first.CommitAsync();
            }

            if (available < 60_00)
            {
                return false;
            }

            await tx.ExecuteAsync(Place, 60_00L);
            return true;
        });

        retried.Attempts.ShouldBe(2, "the first attempt read 100.00 free, wrote its hold after the 70.00 committed and was aborted with 40001");
        seenOnEachAttempt.ShouldBe([100_00, 30_00]);
        retried.Value.ShouldBeFalse();
        (await Held()).ShouldBe(70_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Locking_the_parent_wallet_row_first_turns_the_skew_into_a_plain_conflict_under_read_committed()
    {
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);
        await using var second = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        (await TryPlace(first, 70_00, lockWalletFirst: true)).ShouldBeTrue();
        var secondPlace = TryPlace(second, 60_00, lockWalletFirst: true);
        await ShouldStayBlockedAsync(secondPlace);
        await first.CommitAsync();

        (await secondPlace).ShouldBeFalse();
        await second.CommitAsync();
        (await Held()).ShouldBe(70_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Locking_and_checking_in_one_statement_still_skews_because_the_sum_keeps_the_old_snapshot()
    {
        const string LockAndCheck = "SELECT w.balance - COALESCE((SELECT SUM(amount) FROM hold h WHERE h.wallet_id = w.id), 0)::bigint FROM wallet w WHERE w.id = 1 FOR UPDATE OF w";
        await using var first = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);
        await using var second = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        (await first.ScalarAsync<long>(LockAndCheck)).ShouldBe(100_00);
        await first.ExecuteAsync(Place, 70_00L);
        var secondCheck = second.ScalarAsync<long>(LockAndCheck);
        await ShouldStayBlockedAsync(secondCheck);
        await first.CommitAsync();

        (await secondCheck).ShouldBe(100_00, "the wallet row was re-fetched after the wait, but the subquery still read the statement's original snapshot");
        await second.RollbackAsync();
    }

    [RequiresInfraFact(5432)]
    public async Task Thirty_concurrent_holds_through_serializable_with_retry_never_hold_more_than_the_balance()
    {
        var placed = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => SerializableRetry.RunAsync(Db.Data, tx => TryPlace(tx, 30_00))));

        placed.Count(p => p.Value).ShouldBe(3);
        (await Held()).ShouldBe(90_00);
    }
}
