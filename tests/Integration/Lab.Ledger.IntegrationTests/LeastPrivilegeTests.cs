using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.IntegrationTests;

/// <summary>Skipped unless Postgres answers on <see cref="LedgerDatabase.Port"/> (LAB_POSTGRES_PORT, 5432 by default).</summary>
public sealed class RequiresLedgerPostgresFactAttribute : FactAttribute
{
    public RequiresLedgerPostgresFactAttribute()
    {
        if (!RequiresInfraFactAttribute.IsReachable(LedgerDatabase.Port))
        {
            Skip = $"Infrastructure not running: localhost:{LedgerDatabase.Port} refused the connection (run `make up-infra`).";
        }
    }
}

public sealed class RequiresLedgerPostgresTheoryAttribute : TheoryAttribute
{
    public RequiresLedgerPostgresTheoryAttribute()
    {
        if (!RequiresInfraFactAttribute.IsReachable(LedgerDatabase.Port))
        {
            Skip = $"Infrastructure not running: localhost:{LedgerDatabase.Port} refused the connection (run `make up-infra`).";
        }
    }
}

/// <summary>
/// A database of its own, migrated by <see cref="LedgerMigration"/> as the superuser the containers start with, and an application role of
/// its own with its own password. Both are dropped at the end, so the run never touches the shared ledger database or another run's role.
/// </summary>
public sealed class LedgerDatabase : IAsyncLifetime
{
    public static readonly int Port = int.TryParse(Environment.GetEnvironmentVariable("LAB_POSTGRES_PORT"), out var port) ? port : 5432;

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..10];
    private readonly List<string> _roles = [];
    private readonly List<string> _databases = [];

    public string Name => $"ledger_lp_{_suffix}";

    public string AppRole => $"ledger_app_{_suffix}";

    public string AppPassword { get; } = Guid.NewGuid().ToString("N");

    public NpgsqlDataSource Owner { get; private set; } = null!;

    public NpgsqlDataSource App { get; private set; } = null!;

    public string OwnerConnection => Connection(Name, "lab", "lab");

    public string AppConnection => Connection(Name, AppRole, AppPassword);

    public static string Connection(string database, string user, string password) =>
        $"Host=localhost;Port={Port};Username={user};Password={password};Database={database};Pooling=false";

    public async Task InitializeAsync()
    {
        if (!RequiresInfraFactAttribute.IsReachable(Port))
        {
            return;
        }

        await CreateDatabaseAsync(Name);
        Track(AppRole);
        Owner = NpgsqlDataSource.Create(OwnerConnection);
        var result = await LedgerMigration.ApplyAsync(Owner, new LedgerAppRole(AppRole, AppPassword), default);
        result.Violations.ShouldBeEmpty();
        App = NpgsqlDataSource.Create(AppConnection);
    }

    public async Task CreateDatabaseAsync(string name)
    {
        _databases.Add(name);
        await using var admin = NpgsqlDataSource.Create(Connection("postgres", "lab", "lab"));
        await using var create = admin.CreateCommand($"CREATE DATABASE \"{name}\"");
        await create.ExecuteNonQueryAsync();
    }

    public void Track(string role) => _roles.Add(role);

    public async Task DisposeAsync()
    {
        if (!RequiresInfraFactAttribute.IsReachable(Port))
        {
            return;
        }

        if (Owner is not null)
        {
            await Owner.DisposeAsync();
        }

        if (App is not null)
        {
            await App.DisposeAsync();
        }

        await using var admin = NpgsqlDataSource.Create(Connection("postgres", "lab", "lab"));
        foreach (var database in _databases)
        {
            await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }

        foreach (var role in _roles)
        {
            await using var drop = admin.CreateCommand($"DROP ROLE IF EXISTS \"{role}\"");
            await drop.ExecuteNonQueryAsync();
        }
    }
}

public sealed class LeastPrivilegeTests(LedgerDatabase db) : IClassFixture<LedgerDatabase>
{
    private const string InsufficientPrivilege = "42501";

    private static readonly AuthSettings Settings = new(new string('p', 48));
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static Journal Fund(string reference, string tenant, Guid customer, long amount) =>
        Books.FundWallet(reference, tenant, customer, "GBP", amount, Now).Value;

    private static string NewTenant() => "t" + Guid.NewGuid().ToString("N")[..8];

    private async Task<string> SeedAsync()
    {
        var tenant = NewTenant();
        var store = new PostgresJournalStore(db.App);
        (await store.PostAsync(Fund("seed", tenant, Guid.NewGuid(), 10_00), default)).IsSuccess.ShouldBeTrue();
        return tenant;
    }

    private static async Task ExecAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(NpgsqlDataSource source, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Edits the book the way a DBA with the superuser could: with session_replication_role = replica, no ordinary trigger fires.</summary>
    private async Task TamperAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await db.Owner.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var replica = new NpgsqlCommand("SET LOCAL session_replication_role = replica", connection, transaction))
        {
            await replica.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            (await command.ExecuteNonQueryAsync()).ShouldBeGreaterThan(0);
        }

        await transaction.CommitAsync();
    }

    [RequiresLedgerPostgresTheory]
    [InlineData("UPDATE ledger_postings SET amount = amount + 1")]
    [InlineData("DELETE FROM ledger_postings")]
    [InlineData("UPDATE ledger_journals SET memo = 'edited'")]
    [InlineData("DELETE FROM ledger_journals")]
    [InlineData("TRUNCATE ledger_postings")]
    [InlineData("TRUNCATE ledger_journals CASCADE")]
    [InlineData("TRUNCATE ledger_balances")]
    [InlineData("DELETE FROM ledger_balances")]
    [InlineData("UPDATE ledger_balances SET tenant_id = 'other'")]
    [InlineData("UPDATE ledger_balances SET account = account || ':moved'")]
    [InlineData("DROP TRIGGER ledger_postings_append_only ON ledger_postings")]
    [InlineData("DROP TRIGGER ledger_journals_append_only ON ledger_journals")]
    [InlineData("DROP TRIGGER ledger_postings_no_truncate ON ledger_postings")]
    [InlineData("ALTER TABLE ledger_postings DISABLE TRIGGER ledger_postings_append_only")]
    [InlineData("ALTER TABLE ledger_balances DROP CONSTRAINT ledger_balance_never_negative")]
    [InlineData("DROP TABLE ledger_postings")]
    [InlineData("CREATE TABLE ledger_shadow (id int)")]
    [InlineData("CREATE OR REPLACE FUNCTION ledger_forbid_change() RETURNS trigger AS $$ BEGIN RETURN NEW; END $$ LANGUAGE plpgsql")]
    [InlineData("SET session_replication_role = replica")]
    [InlineData("DELETE FROM ledger_ops_items")]
    [InlineData("DELETE FROM ledger_fund_hold_due")]
    [InlineData("INSERT INTO ledger_tenant_fences (tenant_id, state) VALUES ('anyone', 'frozen')")]
    public async Task The_service_role_cannot_change_erase_or_unprotect_the_book(string sql)
    {
        await SeedAsync();
        var lines = await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_postings");

        var refused = await Should.ThrowAsync<PostgresException>(() => ExecAsync(db.App, sql));

        refused.SqlState.ShouldBe(InsufficientPrivilege, refused.MessageText);
        (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_postings")).ShouldBe(lines);
        (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM pg_trigger WHERE tgname LIKE 'ledger_%' AND NOT tgisinternal AND tgenabled = 'O'")).ShouldBe(6);
    }

    [RequiresLedgerPostgresTheory]
    [InlineData("ledger_journals CASCADE")]
    [InlineData("ledger_postings")]
    [InlineData("ledger_balances")]
    public async Task Truncating_the_book_is_refused_even_for_its_owner(string table)
    {
        await SeedAsync();
        var lines = await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_postings");
        var balances = await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_balances");

        var refused = await Should.ThrowAsync<PostgresException>(() => ExecAsync(db.Owner, $"TRUNCATE {table}"));

        refused.SqlState.ShouldBe(PostgresErrorCodes.RaiseException);
        refused.MessageText.ShouldContain("append-only");
        (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_postings")).ShouldBe(lines);
        (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_balances")).ShouldBe(balances);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_service_role_runs_every_store_the_ledger_uses()
    {
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var other = Guid.NewGuid();
        var time = TimeProvider.System;
        var keys = new PostgresLedgerIdempotencyStore(db.App, time, LedgerIdempotencyOptions.Default);
        var book = new PostgresJournalStore(db.App, recordsIdempotency: true);
        var owner = new IdempotencyOwner(tenant, "bank", "fund", Guid.NewGuid().ToString("N"));

        var reservation = await keys.ReserveAsync(owner, "hash", default);
        reservation.State.ShouldBe(ReservationState.Started);
        using (LedgerIdempotencyContext.Enter(owner, reservation.Token))
        {
            (await book.PostAsync(Fund("fund-1", tenant, customer, 100_00), default)).Value.ShouldBe(PostOutcome.Posted);
        }

        (await keys.JournalsOfAsync(owner, default))!.ShouldBe(["fund-1"]);
        (await keys.RenewAsync(owner, reservation.Token, default)).ShouldBeTrue();
        (await keys.CompleteAsync(owner, reservation.Token, new StoredResponse(201, null, "application/json", "{}"u8.ToArray()), default)).ShouldBeTrue();
        (await keys.SweepAsync(Now.AddDays(31), 10, default)).ShouldBeGreaterThanOrEqualTo(1);
        var abandoned = new IdempotencyOwner(tenant, "bank", "fund", Guid.NewGuid().ToString("N"));
        (await keys.ReleaseAsync(abandoned, (await keys.ReserveAsync(abandoned, "hash", default)).Token, default)).ShouldBeTrue();

        var spend = Journal.Create("move", tenant, "GBP", "move", Now,
            [new(AccountCode.Wallet(tenant, customer, "GBP"), -30_00), new(AccountCode.Wallet(tenant, other, "GBP"), 30_00)]).Value;
        (await book.PostAsync(spend, default)).Value.ShouldBe(PostOutcome.Posted);
        (await book.PostAsync(spend, default)).Value.ShouldBe(PostOutcome.Duplicate);
        (await book.BalanceAsync(AccountCode.Wallet(tenant, customer, "GBP"), default)).ShouldBe(70_00);
        (await book.JournalsAsync(AccountCode.Wallet(tenant, customer, "GBP"), default)).Count.ShouldBe(2);
        (await book.ByReferenceAsync(tenant, "move", default)).ShouldNotBeNull();
        (await book.FenceOfAsync(tenant, default)).ShouldBeNull();
        var stored = await book.BalancesAsync(tenant, default);
        var fromPostings = await book.BalancesFromPostingsAsync(tenant, default);
        stored.OrderBy(b => b.Key, StringComparer.Ordinal).ShouldBe(fromPostings.OrderBy(b => b.Key, StringComparer.Ordinal));
        stored.Count.ShouldBe(3);

        var ops = new PostgresOpsStore(db.App);
        var item = OpsItem.Open(tenant, BookIntegrityKinds.BalanceDrift, "subject", "detail", Now);
        (await ops.TryInsertAsync(item, default)).ShouldBeTrue();
        (await ops.TryReplaceAsync(item.Assign("ana", "ana", Now).Value, item.Version, default)).ShouldBeTrue();
        (await ops.ListAsync(tenant, null, default)).Single().Owner.ShouldBe("ana");

        var holds = new PostgresFundHoldSchedule(db.App);
        var hold = new FundHoldDue(Guid.NewGuid(), tenant, customer, "GBP", 5_00, "shop", Now.AddMinutes(-2), Now.AddMinutes(-1));
        await holds.ScheduleAsync(hold, default);
        (await holds.ClaimDueAsync(Now, 1000, TimeSpan.FromSeconds(30), default)).ShouldContain(d => d.HoldId == hold.HoldId);
        await holds.CloseAsync(hold.HoldId, FundHoldOutcomes.NeverPlaced, Now, default);
        await holds.ReopenAsync(hold.HoldId, default);
        (await holds.OutcomeOfAsync(hold.HoldId, default)).ShouldBeNull();

        await using var connection = await db.App.OpenConnectionAsync();
        (await LedgerPrivileges.ViolationsAsync(connection, null, db.AppRole, default)).ShouldBeEmpty();
    }

    [RequiresLedgerPostgresFact]
    public async Task The_ledger_api_books_money_and_replays_a_key_while_connected_as_the_service_role()
    {
        await using var factory = Ledger(db.AppConnection);
        using var client = factory.CreateClient();
        var customer = Guid.NewGuid();
        var key = Guid.NewGuid().ToString();

        var first = await client.SendAsync(FundRequest(customer, key));
        var replay = await client.SendAsync(FundRequest(customer, key));

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        replay.StatusCode.ShouldBe(HttpStatusCode.Created);
        replay.Headers.GetValues("Idempotency-Replayed").ShouldBe(["true"]);
        (await replay.Content.ReadAsStringAsync()).ShouldBe(await first.Content.ReadAsStringAsync());
        (await first.Content.ReadFromJsonAsync<WalletResponse>())!.BalanceMinor.ShouldBe(25_00);
        (await new PostgresJournalStore(db.Owner).BalanceAsync(AccountCode.Wallet("uk", customer, "GBP"), default)).ShouldBe(25_00);
    }

    [RequiresLedgerPostgresFact]
    public async Task A_ledger_with_a_migrated_schema_will_not_start_as_the_superuser_that_owns_the_book()
    {
        await using var factory = Ledger(db.OwnerConnection);

        var refused = Should.Throw<InvalidOperationException>(() => factory.CreateClient());

        refused.Message.ShouldContain("lab is a superuser");
        refused.Message.ShouldContain("lab owns ledger_postings");
    }

    [RequiresLedgerPostgresFact]
    public async Task The_migration_keeps_an_existing_book_and_converges_a_sloppy_role_to_the_exact_grants()
    {
        var legacy = $"{db.Name}_legacy";
        var role = $"{db.AppRole}_old";
        await db.CreateDatabaseAsync(legacy);
        db.Track(role);
        await using var owner = NpgsqlDataSource.Create(LedgerDatabase.Connection(legacy, "lab", "lab"));
        await PostgresJournalStore.EnsureAsync(owner, default);
        await PostgresOpsStore.EnsureAsync(owner, default);
        await PostgresFundHoldSchedule.EnsureAsync(owner, default);
        await PostgresLedgerIdempotencyStore.EnsureAsync(owner, default);
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var store = new PostgresJournalStore(owner);
        await store.PostAsync(Fund("before-the-split", tenant, customer, 42_00), default);
        await ExecAsync(owner, "CREATE TABLE statement_search_lines (id int); INSERT INTO statement_search_lines VALUES (1)");
        await ExecAsync(owner, $"CREATE ROLE \"{role}\" LOGIN CREATEDB PASSWORD 'old-password'; GRANT ALL ON ledger_postings TO \"{role}\"");

        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "new-password"), default)).Succeeded.ShouldBeTrue();
        var second = await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "new-password"), default);

        second.Succeeded.ShouldBeTrue();
        second.RoleCreated.ShouldBeFalse();
        (await store.BalanceAsync(AccountCode.Wallet(tenant, customer, "GBP"), default)).ShouldBe(42_00);
        (await ScalarAsync(owner, "SELECT COUNT(*) FROM statement_search_lines")).ShouldBe(1);
        (await ScalarAsync(owner, "SELECT COUNT(*) FROM pg_trigger WHERE tgname LIKE 'ledger_%' AND NOT tgisinternal")).ShouldBe(6);
        (await ScalarAsync(owner, "SELECT COUNT(*) FROM pg_roles WHERE rolname = @r AND NOT rolcreatedb AND NOT rolsuper AND rolcanlogin", ("r", role))).ShouldBe(1);
        (await GrantsAsync(owner, role)).ShouldBe(
        [
            "ledger_balances INSERT", "ledger_balances SELECT", "ledger_balances UPDATE (balance)",
            "ledger_fund_hold_due INSERT", "ledger_fund_hold_due SELECT", "ledger_fund_hold_due UPDATE",
            "ledger_idempotency DELETE", "ledger_idempotency INSERT", "ledger_idempotency SELECT", "ledger_idempotency UPDATE",
            "ledger_journals INSERT", "ledger_journals SELECT",
            "ledger_ops_items INSERT", "ledger_ops_items SELECT", "ledger_ops_items UPDATE",
            "ledger_postings INSERT", "ledger_postings SELECT",
            "ledger_tenant_fences SELECT",
        ]);

        await using var app = NpgsqlDataSource.Create(LedgerDatabase.Connection(legacy, role, "new-password"));
        (await new PostgresJournalStore(app).BalanceAsync(AccountCode.Wallet(tenant, customer, "GBP"), default)).ShouldBe(42_00);
        (await Should.ThrowAsync<PostgresException>(() => ExecAsync(app, "UPDATE ledger_postings SET amount = amount"))).SqlState.ShouldBe(InsufficientPrivilege);
        (await Should.ThrowAsync<PostgresException>(() => ExecAsync(app, "SELECT * FROM statement_search_lines"))).SqlState.ShouldBe(InsufficientPrivilege);
        await using var stale = NpgsqlDataSource.Create(LedgerDatabase.Connection(legacy, role, "old-password"));
        (await Should.ThrowAsync<PostgresException>(() => ExecAsync(stale, "SELECT 1"))).SqlState.ShouldBe(PostgresErrorCodes.InvalidPassword);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_migration_refuses_to_hand_the_service_the_owner_or_an_existing_superuser()
    {
        var superuser = $"{db.AppRole}_su";
        db.Track(superuser);
        await ExecAsync(db.Owner, $"CREATE ROLE \"{superuser}\" LOGIN SUPERUSER");

        var asOwner = await LedgerMigration.ApplyAsync(db.Owner, new LedgerAppRole("lab", "lab"), default);
        var asSuperuser = await LedgerMigration.ApplyAsync(db.Owner, new LedgerAppRole(superuser, "x"), default);

        asOwner.Succeeded.ShouldBeFalse();
        asOwner.Violations.Single().ShouldContain("is the migration owner itself");
        asSuperuser.Succeeded.ShouldBeFalse();
        asSuperuser.Violations.Single().ShouldContain("existing superuser");
        (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM pg_roles WHERE rolname = @r AND rolsuper", ("r", superuser))).ShouldBe(1);
        (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM information_schema.table_privileges WHERE grantee = @r", ("r", superuser))).ShouldBe(0);
    }

    [RequiresLedgerPostgresFact]
    public async Task A_posting_edited_behind_the_service_is_found_on_its_account_and_its_journal()
    {
        var tenant = NewTenant();
        var bystander = NewTenant();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var store = new PostgresJournalStore(db.App);
        await store.PostAsync(Fund("fund-a", tenant, a, 100_00), default);
        await store.PostAsync(Fund("fund-b", tenant, b, 50_00), default);
        await store.PostAsync(Journal.Create("a-to-b", tenant, "GBP", "x", Now,
            [new(AccountCode.Wallet(tenant, a, "GBP"), -20_00), new(AccountCode.Wallet(tenant, b, "GBP"), 20_00)]).Value, default);
        await store.PostAsync(Fund("fund-c", bystander, Guid.NewGuid(), 10_00), default);
        (await CheckOf(tenant)).Clean.ShouldBeTrue();

        await TamperAsync(
            "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a')",
            ("a", AccountCode.Wallet(tenant, a, "GBP")), ("t", tenant));

        var check = await CheckOf(tenant);
        check.Drifts.ShouldBe([new BalanceDrift(AccountCode.Wallet(tenant, a, "GBP"), 80_00, 87_00)]);
        check.Unbalanced.Single().ShouldSatisfyAllConditions(
            j => j.Reference.ShouldBe("fund-a"), j => j.Sum.ShouldBe(7_00), j => j.Lines.ShouldBe(2));
        (await CheckOf(bystander)).Clean.ShouldBeTrue();
    }

    [RequiresLedgerPostgresFact]
    public async Task A_balance_edited_behind_the_service_is_found_and_opens_one_ops_item_however_often_the_check_runs()
    {
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        await new PostgresJournalStore(db.App).PostAsync(Fund("fund", tenant, customer, 30_00), default);
        await TamperAsync("UPDATE ledger_balances SET balance = balance + 1 WHERE account = @a", ("a", wallet));
        var ops = new PostgresOpsStore(db.App);
        var check = new BookIntegrityCheck(new PostgresJournalStore(db.App), new OpsService(ops, TimeProvider.System), TimeProvider.System);

        var first = await check.RunAsync(default);
        var second = await check.RunAsync(default);

        first.Tenants.Single(t => t.TenantId == tenant).Drifts.ShouldBe([new BalanceDrift(wallet, 30_01, 30_00)]);
        first.Tenants.Single(t => t.TenantId == tenant).Unbalanced.ShouldBeEmpty();
        second.Opened.ShouldBe(0);
        var item = (await ops.ListAsync(tenant, null, default)).ShouldHaveSingleItem();
        item.Kind.ShouldBe(BookIntegrityKinds.BalanceDrift);
        item.Subject.ShouldBe(wallet);
        item.Status.ShouldBe(OpsStatus.Open);
        (item.DueAt - item.OpenedAt).ShouldBe(TimeSpan.FromHours(4));
        item.Detail.ShouldContain("is 3001, but its postings add up to 3000");
    }

    [RequiresLedgerPostgresFact]
    public async Task An_amount_edited_to_overflow_the_sum_still_shows_up_as_drift()
    {
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var store = new PostgresJournalStore(db.App);
        await store.PostAsync(Fund("first", tenant, customer, 10_00), default);
        await store.PostAsync(Fund("second", tenant, customer, 10_00), default);

        await TamperAsync(
            "UPDATE ledger_postings SET amount = 9223372036854775807 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'second')",
            ("a", wallet), ("t", tenant));

        var check = await CheckOf(tenant);
        check.Drifts.ShouldBe([new BalanceDrift(wallet, 20_00, long.MaxValue)]);
        check.Unbalanced.Single().Reference.ShouldBe("second");
    }

    [RequiresLedgerPostgresFact]
    public async Task A_deleted_balance_row_and_a_journal_stripped_of_its_lines_both_show_up()
    {
        var tenant = NewTenant();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var store = new PostgresJournalStore(db.App);
        await store.PostAsync(Fund("kept", tenant, a, 40_00), default);
        await store.PostAsync(Fund("stripped", tenant, b, 15_00), default);

        await TamperAsync("DELETE FROM ledger_balances WHERE account = @a", ("a", AccountCode.Wallet(tenant, a, "GBP")));
        await TamperAsync(
            "DELETE FROM ledger_postings WHERE journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'stripped')", ("t", tenant));

        var check = await CheckOf(tenant);
        check.Drifts.OrderBy(d => d.Account, StringComparer.Ordinal).ShouldBe(new BalanceDrift[]
        {
            new(AccountCode.Clearing(tenant, "GBP"), -55_00, -40_00),
            new(AccountCode.Wallet(tenant, a, "GBP"), null, 40_00),
            new(AccountCode.Wallet(tenant, b, "GBP"), 15_00, 0),
        }.OrderBy(d => d.Account, StringComparer.Ordinal));
        check.Unbalanced.Single().ShouldSatisfyAllConditions(j => j.Reference.ShouldBe("stripped"), j => j.Sum.ShouldBe(0), j => j.Lines.ShouldBe(0));
    }

    [RequiresLedgerPostgresFact]
    public async Task Verify_prints_the_drifted_account_of_each_tenant_and_exits_with_2()
    {
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        await new PostgresJournalStore(db.App).PostAsync(Fund("fund", tenant, customer, 12_00), default);
        await TamperAsync("UPDATE ledger_balances SET balance = balance - 200 WHERE account = @a", ("a", wallet));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Postgres:ConnectionString"] = db.AppConnection }).Build();
        var output = new StringWriter();

        var exit = await LedgerVerifyCommand.RunAsync(configuration, output, default);

        exit.ShouldBe(2);
        var text = output.ToString();
        text.ShouldContain($"tenant {tenant}: 2 accounts, 1 journals, DRIFT");
        text.ShouldContain($"  account {wallet}: the stored balance is off by -200 from the sum of its postings");
        text.ShouldNotContain("1000");
    }

    private async Task<TenantBookCheck> CheckOf(string tenant) =>
        (await new PostgresJournalStore(db.App).VerifyAsync(default)).Single(t => t.TenantId == tenant);

    private static async Task<List<string>> GrantsAsync(NpgsqlDataSource source, string role)
    {
        await using var command = source.CreateCommand("""
            SELECT table_name || ' ' || privilege_type FROM information_schema.table_privileges WHERE grantee = @r
            UNION ALL
            SELECT table_name || ' ' || privilege_type || ' (' || column_name || ')' FROM information_schema.column_privileges
             WHERE grantee = @r AND privilege_type = 'UPDATE' AND table_name = 'ledger_balances'
            ORDER BY 1
            """);
        command.Parameters.AddWithValue("r", role);
        var grants = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            grants.Add(reader.GetString(0));
        }

        return grants;
    }

    private static WebApplicationFactory<Program> Ledger(string connection) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Postgres:ConnectionString", connection)
            .UseSetting("Postgres:ApplySchemaOnStartup", "false")
            .UseSetting("Holds:ExpiryWorker", "false")
            .UseSetting("Ledger:Idempotency:Sweeper", "false")
            .UseSetting("Ledger:Integrity:Worker", "false"));

    private static HttpRequestMessage FundRequest(Guid customer, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/wallets/fund") { Content = JsonContent.Create(new FundWalletRequest(customer, "GBP", 25_00)) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new TokenIssuer(Settings, TimeProvider.System).Issue("bank", LabRoles.Service, TimeSpan.FromMinutes(5), "uk").Value);
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }
}
