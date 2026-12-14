using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Ledger.IntegrationTests;

public sealed class PostgresJournalTests : IAsyncLifetime
{
    private const string Connection = "Host=localhost;Username=lab;Password=lab;Database=ledger";

    private NpgsqlDataSource _data = null!;
    private PostgresJournalStore _store = null!;
    private readonly string _tenant = "t" + Guid.NewGuid().ToString("N")[..8];
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public async Task InitializeAsync()
    {
        if (!RequiresInfraFactAttribute.IsReachable(5432))
        {
            return;
        }

        _data = NpgsqlDataSource.Create(Connection);
        await PostgresJournalStore.EnsureAsync(_data, default);
        _store = new PostgresJournalStore(_data);
    }

    public async Task DisposeAsync()
    {
        if (_data is not null)
        {
            await _data.DisposeAsync();
        }
    }

    private Journal Fund(string reference, Guid customer, long amount) =>
        Books.FundWallet(reference, _tenant, customer, "GBP", amount, Now).Value;

    [RequiresInfraFact(5432)]
    public async Task Posting_twice_is_a_no_op_the_second_time()
    {
        var customer = Guid.NewGuid();
        var journal = Fund("a", customer, 100_00);

        (await _store.PostAsync(journal, default)).Value.ShouldBe(PostOutcome.Posted);
        (await _store.PostAsync(journal, default)).Value.ShouldBe(PostOutcome.Duplicate);

        (await _store.BalanceAsync(AccountCode.Wallet(_tenant, customer, "GBP"), default)).ShouldBe(100_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Reusing_a_reference_for_other_lines_is_refused()
    {
        var customer = Guid.NewGuid();
        await _store.PostAsync(Fund("a", customer, 100_00), default);

        (await _store.PostAsync(Fund("a", customer, 999_00), default)).Error.Code.ShouldBe("ledger.reference_reused");
        (await _store.BalanceAsync(AccountCode.Wallet(_tenant, customer, "GBP"), default)).ShouldBe(100_00);
    }

    [RequiresInfraFact(5432)]
    public async Task A_journal_that_would_overdraw_a_wallet_lands_nowhere()
    {
        var customer = Guid.NewGuid();
        await _store.PostAsync(Fund("a", customer, 50_00), default);
        var spend = Journal.Create("spend", _tenant, "GBP", "x", Now,
            [new(AccountCode.Wallet(_tenant, customer, "GBP"), -80_00), new(AccountCode.Clearing(_tenant, "GBP"), 80_00)]).Value;

        (await _store.PostAsync(spend, default)).Error.Code.ShouldBe("ledger.insufficient_funds");
        (await _store.BalanceAsync(AccountCode.Wallet(_tenant, customer, "GBP"), default)).ShouldBe(50_00);
        (await _store.JournalsAsync(AccountCode.Wallet(_tenant, customer, "GBP"), default)).Count.ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task The_database_refuses_to_update_or_delete_a_posting()
    {
        var customer = Guid.NewGuid();
        await _store.PostAsync(Fund("a", customer, 10_00), default);

        var update = await Should.ThrowAsync<PostgresException>(async () =>
            await Run("UPDATE ledger_postings SET amount = amount + 1 WHERE account = @a", ("a", AccountCode.Wallet(_tenant, customer, "GBP"))));
        var delete = await Should.ThrowAsync<PostgresException>(async () =>
            await Run("DELETE FROM ledger_journals WHERE tenant_id = @t", ("t", _tenant)));

        update.MessageText.ShouldContain("append-only");
        delete.MessageText.ShouldContain("append-only");
    }

    [RequiresInfraFact(5432)]
    public async Task The_database_refuses_an_unbalanced_journal_even_if_the_service_is_bypassed()
    {
        var id = Guid.NewGuid();
        await using var connection = await _data.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Exec(connection, transaction, "INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, 'raw', @t, 'GBP', 'raw', now())", ("id", id), ("t", _tenant));
        await Exec(connection, transaction, "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@id, 0, @a, 100)", ("id", id), ("a", $"{_tenant}:clearing:bank:GBP"));

        var commit = await Should.ThrowAsync<PostgresException>(async () => await transaction.CommitAsync());

        commit.MessageText.ShouldContain("does not add up to zero");
    }

    [RequiresInfraFact(5432)]
    public async Task The_database_refuses_a_negative_wallet_even_if_the_service_is_bypassed()
    {
        var wallet = $"{_tenant}:wallet:{Guid.NewGuid():N}:GBP";

        var insert = await Should.ThrowAsync<PostgresException>(async () =>
            await Run("INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, -1)", ("a", wallet), ("t", _tenant)));

        insert.ConstraintName.ShouldBe("ledger_balance_never_negative");
    }

    [RequiresInfraFact(5432)]
    public async Task Concurrent_spends_never_overdraw()
    {
        var customer = Guid.NewGuid();
        await _store.PostAsync(Fund("seed", customer, 100_00), default);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            _store.PostAsync(Journal.Create($"spend-{i}", _tenant, "GBP", "x", Now,
                [new(AccountCode.Wallet(_tenant, customer, "GBP"), -30_00), new(AccountCode.Clearing(_tenant, "GBP"), 30_00)]).Value, default)));

        results.Count(r => r.IsSuccess).ShouldBe(3);
        (await _store.BalanceAsync(AccountCode.Wallet(_tenant, customer, "GBP"), default)).ShouldBe(10_00);
    }

    [RequiresInfraFact(5432)]
    public async Task Stored_balances_equal_the_balances_recomputed_from_the_postings()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await _store.PostAsync(Fund("1", a, 70_00), default);
        await _store.PostAsync(Fund("2", b, 30_00), default);
        await _store.PostAsync(Journal.Create("t", _tenant, "GBP", "x", Now,
            [new(AccountCode.Wallet(_tenant, a, "GBP"), -20_00), new(AccountCode.Wallet(_tenant, b, "GBP"), 20_00)]).Value, default);

        var stored = await _store.BalancesAsync(_tenant, default);
        var recomputed = await _store.BalancesFromPostingsAsync(_tenant, default);

        stored.OrderBy(x => x.Key).ShouldBe(recomputed.OrderBy(x => x.Key));
        stored.Values.Sum().ShouldBe(0);
    }

    private async Task Run(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = _data.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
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

    [RequiresInfraFact(5432)]
    public async Task A_term_deposit_reward_on_a_huge_principal_posts_the_exact_amount_instead_of_a_wrapped_one()
    {
        var customer = Guid.NewGuid();
        var principal = long.MaxValue / 8;
        var reward = TermDeposit.RewardFor(principal, 5_000);
        reward.ShouldBe(principal / 2);
        var accrual = Journal.Create("reward", _tenant, "JPY", "reward", Now,
            [new(AccountCode.TermDeposit(_tenant, customer, "JPY"), reward), new(AccountCode.RewardFunding(_tenant, "acme", "JPY"), -reward)]).Value;

        (await _store.PostAsync(accrual, default)).Value.ShouldBe(PostOutcome.Posted);

        (await _store.BalanceAsync(AccountCode.TermDeposit(_tenant, customer, "JPY"), default)).ShouldBe(principal / 2);
        Books.FundWallet("xyz", _tenant, customer, "XYZ", 100, Now).Error.Code.ShouldBe("ledger.invalid_currency");
    }

    [RequiresInfraFact(5432)]
    public async Task A_journal_that_would_overflow_a_balance_is_refused_and_nothing_lands_in_postgres()
    {
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(_tenant, customer, "GBP");
        (await _store.PostAsync(Fund("max", customer, long.MaxValue), default)).Value.ShouldBe(PostOutcome.Posted);

        (await _store.PostAsync(Fund("one-more", customer, 1), default)).Error.ShouldBe(LedgerErrors.AmountOverflow);

        (await _store.BalanceAsync(wallet, default)).ShouldBe(long.MaxValue);
        (await _store.ByReferenceAsync(_tenant, "one-more", default)).ShouldBeNull();
        (await _store.JournalsAsync(wallet, default)).Count.ShouldBe(1);
        (await _store.BalancesFromPostingsAsync(_tenant, default)).OrderBy(b => b.Key, StringComparer.Ordinal)
            .ShouldBe((await _store.BalancesAsync(_tenant, default)).OrderBy(b => b.Key, StringComparer.Ordinal));
    }
}
