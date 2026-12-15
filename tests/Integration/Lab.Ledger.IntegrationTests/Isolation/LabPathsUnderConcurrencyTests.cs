using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// The two places where the lab's money depends on Postgres concurrency control. <see cref="PostgresJournalStore"/> locks the balance rows
/// it is about to change with SELECT FOR UPDATE, in a fixed order, under Read Committed, and lets a unique reference and a CHECK refuse what
/// the application might miss. <see cref="PostgresFundHoldSchedule"/> claims due rows with FOR UPDATE SKIP LOCKED. Each test runs the real
/// store in a schema of its own, with many connections at once.
/// </summary>
[Collection(IsolationRaces.Name)]
public sealed class LabPathsUnderConcurrencyTests : SchemaTest
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly string _tenant = "iso" + Guid.NewGuid().ToString("N")[..8];

    protected override string Prefix => "iso_lab";

    protected override string Tables => PostgresJournalStore.Schema + PostgresFundHoldSchedule.Schema;

    private PostgresJournalStore Store => new(Db.Data);

    private string Wallet(Guid customer) => AccountCode.Wallet(_tenant, customer, "GBP");

    private Journal Fund(string reference, Guid customer, long amount) => Books.FundWallet(reference, _tenant, customer, "GBP", amount, Now).Value;

    private Journal Move(string reference, Guid from, Guid to, long amount) =>
        Journal.Create(reference, _tenant, "GBP", "transfer", Now, [new(Wallet(from), -amount), new(Wallet(to), amount)]).Value;

    private async Task BalancesMatchThePostings()
    {
        var stored = await Store.BalancesAsync(_tenant, default);
        var recomputed = await Store.BalancesFromPostingsAsync(_tenant, default);
        stored.Where(b => b.Value != 0).ShouldBe(recomputed.Where(b => b.Value != 0), ignoreOrder: true);
    }

    [RequiresInfraFact(5432)]
    public async Task Sixty_concurrent_fundings_of_one_wallet_lose_no_update()
    {
        var customer = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Store.PostAsync(Fund($"fund-{i}", customer, 1_00), default)));

        results.ShouldAllBe(r => r.IsSuccess && r.Value == PostOutcome.Posted);
        (await Store.BalanceAsync(Wallet(customer), default)).ShouldBe(60_00);
        await BalancesMatchThePostings();
    }

    [RequiresInfraFact(5432)]
    public async Task The_same_reference_posted_thirty_times_at_once_lands_exactly_once_even_with_a_pool_of_twenty()
    {
        new NpgsqlConnectionStringBuilder(IsolatedSchema.Connection).MaxPoolSize.ShouldBe(20);
        var customer = Guid.NewGuid();
        var journal = Fund("same-key", customer, 25_00);

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Store.PostAsync(journal, default)));

        results.Count(r => r.IsSuccess && r.Value == PostOutcome.Posted).ShouldBe(1);
        results.Count(r => r.IsSuccess && r.Value == PostOutcome.Duplicate).ShouldBe(29);
        (await Store.BalanceAsync(Wallet(customer), default)).ShouldBe(25_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Transfers_in_opposite_directions_between_two_wallets_never_deadlock_and_conserve_the_money()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await Store.PostAsync(Fund("seed-a", a, 100_00), default);
        await Store.PostAsync(Fund("seed-b", b, 100_00), default);

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(i =>
            Store.PostAsync(i % 2 == 0 ? Move($"ab-{i}", a, b, 1_00) : Move($"ba-{i}", b, a, 1_00), default)));

        results.ShouldAllBe(r => r.IsSuccess && r.Value == PostOutcome.Posted);
        (await Store.BalanceAsync(Wallet(a), default)).ShouldBe(100_00);
        (await Store.BalanceAsync(Wallet(b), default)).ShouldBe(100_00);
        await BalancesMatchThePostings();
    }

    [RequiresInfraFact(5432)]
    public async Task Spends_racing_from_many_connections_stop_exactly_at_zero_and_the_book_still_recomputes()
    {
        var customer = Guid.NewGuid();
        var merchant = Guid.NewGuid();
        await Store.PostAsync(Fund("seed", customer, 50_00), default);

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Store.PostAsync(Move($"spend-{i}", customer, merchant, 7_00), default)));

        results.Count(r => r.IsSuccess).ShouldBe(7);
        results.Where(r => r.IsFailure).ShouldAllBe(r => r.Error.Code == "ledger.insufficient_funds");
        (await Store.BalanceAsync(Wallet(customer), default)).ShouldBe(1_00);
        await BalancesMatchThePostings();
    }

    [RequiresInfraFact(5432)]
    public async Task The_store_keeps_read_committed_even_when_the_database_default_is_serializable()
    {
        var serializableByDefault = new NpgsqlConnectionStringBuilder(IsolatedSchema.Connection)
        {
            SearchPath = Db.Name,
            Options = "-c default_transaction_isolation=serializable",
        };
        await using var data = NpgsqlDataSource.Create(serializableByDefault.ConnectionString);
        await using (var probe = data.CreateCommand("SHOW default_transaction_isolation"))
        {
            ((string)(await probe.ExecuteScalarAsync())!).ShouldBe("serializable");
        }

        var store = new PostgresJournalStore(data);
        var customer = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => store.PostAsync(Fund($"fund-{i}", customer, 1_00), default)));

        results.ShouldAllBe(r => r.IsSuccess && r.Value == PostOutcome.Posted);
        (await store.BalanceAsync(Wallet(customer), default)).ShouldBe(40_00);
    }

    private static FundHoldDue Due(string tenant, DateTimeOffset dueAt) =>
        new(Guid.NewGuid(), tenant, Guid.NewGuid(), "GBP", 10_00, "hotel", dueAt.AddHours(-1), dueAt);

    [RequiresInfraFact(5432)]
    public async Task Eight_replicas_claiming_due_holds_at_once_never_claim_the_same_hold_twice()
    {
        var schedule = new PostgresFundHoldSchedule(Db.Data);
        var dues = Enumerable.Range(0, 40).Select(i => Due(_tenant, Now.AddMinutes(-i - 1))).ToList();
        foreach (var due in dues)
        {
            await schedule.ScheduleAsync(due, default);
        }

        var replicas = Enumerable.Range(0, 8)
            .Select(_ => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(IsolatedSchema.Connection) { SearchPath = Db.Name, MaxPoolSize = 2 }.ConnectionString))
            .ToList();
        try
        {
            var claims = await Task.WhenAll(replicas.Select(r => new PostgresFundHoldSchedule(r).ClaimDueAsync(Now, 10, TimeSpan.FromMinutes(5), default)));
            var claimed = claims.SelectMany(c => c).Select(d => d.HoldId).ToList();

            claimed.Count.ShouldBe(claimed.Distinct().Count());
            claimed.Count.ShouldBe(40);
            claimed.ShouldBe(dues.Select(d => d.HoldId), ignoreOrder: true);
            (await schedule.ClaimDueAsync(Now, 100, TimeSpan.FromMinutes(5), default)).ShouldBeEmpty("every hold is leased by the replica that claimed it");
        }
        finally
        {
            foreach (var replica in replicas)
            {
                await replica.DisposeAsync();
            }
        }
    }

    [RequiresInfraFact(5432)]
    public async Task A_row_another_replica_is_claiming_is_skipped_not_waited_for_and_not_taken_twice()
    {
        var schedule = new PostgresFundHoldSchedule(Db.Data);
        var busy = Due(_tenant, Now.AddMinutes(-5));
        var free = Due(_tenant, Now.AddMinutes(-1));
        await schedule.ScheduleAsync(busy, default);
        await schedule.ScheduleAsync(free, default);

        await using var otherReplica = await Tx.BeginAsync(Db.Data);
        await otherReplica.ExecuteAsync("SELECT hold_id FROM ledger_fund_hold_due WHERE hold_id = $1 FOR UPDATE", busy.HoldId);

        var claimed = await schedule.ClaimDueAsync(Now, 10, TimeSpan.FromMinutes(5), default).WaitAsync(TimeSpan.FromSeconds(5));

        claimed.Select(d => d.HoldId).ShouldBe([free.HoldId]);
        await otherReplica.RollbackAsync();
    }

    [RequiresInfraFact(5432)]
    public async Task Without_a_lock_two_replicas_reading_then_leasing_both_take_the_same_hold()
    {
        var schedule = new PostgresFundHoldSchedule(Db.Data);
        var due = Due(_tenant, Now.AddMinutes(-1));
        await schedule.ScheduleAsync(due, default);
        const string Open = "SELECT COUNT(*) FROM ledger_fund_hold_due WHERE hold_id = $1 AND outcome IS NULL AND (lease_until IS NULL OR lease_until <= now())";
        const string Lease = "UPDATE ledger_fund_hold_due SET lease_until = now() + interval '5 minutes', attempts = attempts + 1 WHERE hold_id = $1";

        await using var first = await Tx.BeginAsync(Db.Data);
        await using var second = await Tx.BeginAsync(Db.Data);
        (await first.ScalarAsync<long>(Open, due.HoldId)).ShouldBe(1);
        (await second.ScalarAsync<long>(Open, due.HoldId)).ShouldBe(1);
        await first.ExecuteAsync(Lease, due.HoldId);
        await first.CommitAsync();
        await second.ExecuteAsync(Lease, due.HoldId);
        await second.CommitAsync();

        (await Db.ScalarAsync<int>($"SELECT attempts FROM ledger_fund_hold_due WHERE hold_id = '{due.HoldId}'")).ShouldBe(2, "both replicas believed the hold was theirs");
    }
}
