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
    private Task TamperAsync(string sql, params (string Name, object Value)[] parameters) => TamperAsync(db.Owner, sql, parameters);

    private static async Task TamperAsync(NpgsqlDataSource owner, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await owner.OpenConnectionAsync();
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
    [InlineData("CREATE TEMP TABLE ledger_postings (journal_id uuid, amount bigint)")]
    [InlineData("INSERT INTO ledger_accepted_journals (journal_id, total, lines, fingerprint, reason, accepted_by, at) SELECT id, 0, 0, '', 'quiet', 'me', now() FROM ledger_journals")]
    [InlineData("SET ROLE lab")]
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
        (await ScalarAsync(owner, "SELECT COUNT(*) FROM pg_authid WHERE rolname = @r AND rolpassword LIKE 'SCRAM-SHA-256$4096:%'", ("r", role))).ShouldBe(1);
        (await GrantsAsync(owner, role)).ShouldBe(
        [
            "ledger_accepted_journals SELECT",
            "ledger_balances INSERT", "ledger_balances SELECT", "ledger_balances UPDATE (balance)",
            "ledger_fund_hold_due INSERT", "ledger_fund_hold_due SELECT", "ledger_fund_hold_due UPDATE",
            "ledger_idempotency DELETE", "ledger_idempotency INSERT", "ledger_idempotency SELECT", "ledger_idempotency UPDATE",
            "ledger_journals INSERT", "ledger_journals SELECT",
            "ledger_ops_items INSERT", "ledger_ops_items SELECT", "ledger_ops_items UPDATE",
            "ledger_postings INSERT", "ledger_postings SELECT",
            "ledger_tenant_fences SELECT",
            "ledger_tenants INSERT", "ledger_tenants SELECT",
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
        text.ShouldContain($"tenant {tenant}: 2 accounts, 1 journal, DRIFT");
        text.ShouldContain($"  account {wallet}: the stored balance is off by -200 from the sum of its postings");
        text.ShouldNotContain("1000");
    }

    [RequiresLedgerPostgresFact]
    public async Task A_temporary_table_named_ledger_postings_cannot_hide_a_one_sided_journal_from_the_balance_check()
    {
        var tenant = NewTenant();
        var wallet = AccountCode.Wallet(tenant, Guid.NewGuid(), "GBP");
        await ExecAsync(db.Owner, $"GRANT TEMPORARY ON DATABASE \"{db.Name}\" TO \"{db.AppRole}\"");
        try
        {
            await using var connection = await db.App.OpenConnectionAsync();
            await using (var shadow = new NpgsqlCommand("CREATE TEMP TABLE ledger_postings (journal_id uuid, amount bigint)", connection))
            {
                await shadow.ExecuteNonQueryAsync();
            }

            var journal = Guid.NewGuid();
            await using var transaction = await LedgerTenantSession.BeginAsync(connection, tenant, default);
            await using (var mint = new NpgsqlCommand("""
                INSERT INTO public.ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, 'mint', @t, 'GBP', 'mint', now());
                INSERT INTO public.ledger_postings (journal_id, line, account, amount) VALUES (@id, 1, @a, 1000000);
                INSERT INTO public.ledger_balances (account, tenant_id, balance) VALUES (@a, @t, 1000000);
                """, connection, transaction))
            {
                mint.Parameters.AddWithValue("id", journal);
                mint.Parameters.AddWithValue("t", tenant);
                mint.Parameters.AddWithValue("a", wallet);
                await mint.ExecuteNonQueryAsync();
            }

            var refused = await Should.ThrowAsync<PostgresException>(() => transaction.CommitAsync());

            refused.SqlState.ShouldBe(PostgresErrorCodes.RaiseException);
            refused.MessageText.ShouldContain("does not add up to zero");
            (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_journals WHERE tenant_id = @t", ("t", tenant))).ShouldBe(0);
            (await ScalarAsync(db.Owner, "SELECT COUNT(*) FROM ledger_balances WHERE account = @a", ("a", wallet))).ShouldBe(0);
        }
        finally
        {
            await ExecAsync(db.Owner, $"REVOKE TEMPORARY ON DATABASE \"{db.Name}\" FROM \"{db.AppRole}\"");
        }
    }

    [RequiresLedgerPostgresFact]
    public async Task The_privilege_check_refuses_temporary_tables_and_the_migration_takes_them_away_from_everyone()
    {
        await using var book = await FreshBookAsync("temp");
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM pg_database WHERE datname = current_database() AND has_database_privilege('public', datname, 'TEMPORARY')")).ShouldBe(0);
        await ExecAsync(book.Owner, $"GRANT TEMPORARY ON DATABASE \"{book.Database}\" TO PUBLIC");

        await using (var connection = await book.App.OpenConnectionAsync())
        {
            (await LedgerPrivileges.ViolationsAsync(connection, null, book.Role, default)).ShouldBe([$"{book.Role} can create temporary tables, which could stand in for a ledger table in a function that does not pin its search_path"]);
        }

        (await LedgerMigration.ApplyAsync(book.Owner, book.AppRole, default)).Succeeded.ShouldBeTrue();
        (await Should.ThrowAsync<PostgresException>(() => ExecAsync(book.App, "CREATE TEMP TABLE scratch (id int)"))).SqlState.ShouldBe(InsufficientPrivilege);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_migration_takes_back_a_membership_hidden_behind_noinherit_and_the_check_refuses_one_that_is_left()
    {
        await using var book = await FreshBookAsync("member");
        await ExecAsync(book.Owner, $"ALTER ROLE \"{book.Role}\" NOINHERIT; GRANT lab TO \"{book.Role}\"");

        await using (var connection = await book.App.OpenConnectionAsync())
        {
            (await LedgerPrivileges.ViolationsAsync(connection, null, book.Role, default)).ShouldBe([$"{book.Role} is a member of lab, so SET ROLE lab hands it that role's privileges"]);
        }

        var migrated = await LedgerMigration.ApplyAsync(book.Owner, book.AppRole, default);

        migrated.Succeeded.ShouldBeTrue();
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM pg_auth_members a JOIN pg_roles r ON r.oid = a.member WHERE r.rolname = @r", ("r", book.Role))).ShouldBe(0);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM pg_roles WHERE rolname = @r AND rolinherit", ("r", book.Role))).ShouldBe(1);
        (await Should.ThrowAsync<PostgresException>(() => ExecAsync(book.App, "SET ROLE lab"))).SqlState.ShouldBe(InsufficientPrivilege);
    }

    [RequiresLedgerPostgresFact]
    public async Task A_grant_made_by_another_role_survives_the_revoke_so_the_migration_refuses_instead_of_ignoring_it()
    {
        await using var book = await FreshBookAsync("grantor");
        var grantor = $"{book.Role}_by";
        db.Track(grantor);
        await ExecAsync(book.Owner, $"""
            CREATE ROLE "{grantor}" NOLOGIN;
            GRANT INSERT, UPDATE ON ledger_tenant_fences TO "{grantor}" WITH GRANT OPTION;
            SET ROLE "{grantor}";
            GRANT INSERT, UPDATE ON ledger_tenant_fences TO "{book.Role}";
            RESET ROLE;
            """);

        var again = await LedgerMigration.ApplyAsync(book.Owner, book.AppRole, default);

        again.Succeeded.ShouldBeFalse();
        again.Violations.ShouldBe(
        [
            $"{book.Role} holds INSERT on ledger_tenant_fences, which the ledger never grants it",
            $"{book.Role} holds UPDATE on ledger_tenant_fences, which the ledger never grants it",
        ]);
    }

    [RequiresLedgerPostgresFact]
    public async Task A_correcting_journal_cannot_clear_drift_but_the_owner_rebuild_does_and_the_resolved_item_stays_resolved()
    {
        await using var book = await FreshBookAsync("drift");
        var tenant = NewTenant();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var wallet = AccountCode.Wallet(tenant, a, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, a, 30_00), default);
        await store.PostAsync(Fund("fund-b", tenant, b, 5_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance + 1 WHERE account = @a", ("a", wallet));
        await TamperAsync(book.Owner, "DELETE FROM ledger_balances WHERE account = @a", ("a", AccountCode.Wallet(tenant, b, "GBP")));
        var opsStore = new PostgresOpsStore(book.App);
        var ops = new OpsService(opsStore, TimeProvider.System);
        var check = new BookIntegrityCheck(new PostgresJournalStore(book.App), ops, TimeProvider.System);
        (await check.RunAsync(default)).Opened.ShouldBe(2);
        await ResolveAsync(ops, opsStore, tenant, wallet, "Took the extra penny back with a correcting journal.");

        await store.PostAsync(Journal.Create("take-back", tenant, "GBP", "incident", Now,
            [new(wallet, -1), new(AccountCode.Clearing(tenant, "GBP"), 1)]).Value, default);
        var afterJournal = await check.RunAsync(default);

        afterJournal.Opened.ShouldBe(1);
        (await CheckOf(book.App, tenant)).Drifts.ShouldContain(new BalanceDrift(wallet, 30_00, 29_99));

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Postgres:MigrationConnectionString"] = book.OwnerConnection }).Build();
        var output = new StringWriter();
        var exit = await LedgerRepairCommand.RunAsync(["repair-balances"], configuration, output, default);

        exit.ShouldBe(0);
        var text = output.ToString();
        text.ShouldContain($"  account {wallet}: the stored balance moved by -1 to match its postings");
        text.ShouldContain($"  account {AccountCode.Wallet(tenant, b, "GBP")}: the missing balance row was added from its postings");
        text.ShouldContain("rebuilt 2 balance rows from the postings; no journal or line changed");
        text.ShouldContain("outcome: clean");
        text.ShouldNotContain("2999");
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
        (await store.BalanceAsync(wallet, default)).ShouldBe(29_99);
        (await store.BalanceAsync(AccountCode.Wallet(tenant, b, "GBP"), default)).ShouldBe(5_00);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_postings")).ShouldBe(6);

        foreach (var item in (await opsStore.ListAsync(tenant, null, default)).Where(i => i.Status != OpsStatus.Resolved))
        {
            await ResolveAsync(ops, opsStore, tenant, item.Subject, "Rebuilt the balance from its postings as the owner.");
        }

        var afterRebuild = await check.RunAsync(default);

        afterRebuild.Opened.ShouldBe(0);
        (await opsStore.ListAsync(tenant, null, default)).ShouldAllBe(i => i.Status == OpsStatus.Resolved);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_rebuild_waits_for_a_journal_in_flight_and_never_writes_over_the_balance_it_moved()
    {
        await using var book = await FreshBookAsync("inflight");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var clearing = AccountCode.Clearing(tenant, "GBP");
        await new PostgresJournalStore(book.App).PostAsync(Fund("fund", tenant, customer, 30_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance + 1 WHERE account = @a", ("a", wallet));

        await using var writer = await book.App.OpenConnectionAsync();
        await using var inFlight = await LedgerTenantSession.BeginAsync(writer, tenant, default);
        await using (var post = new NpgsqlCommand("""
            INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, 'in-flight', @t, 'GBP', 'spend', now());
            INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@id, 1, @w, -500), (@id, 2, @c, 500);
            UPDATE ledger_balances SET balance = balance - 500 WHERE account = @w;
            UPDATE ledger_balances SET balance = balance + 500 WHERE account = @c;
            """, writer, inFlight))
        {
            post.Parameters.AddWithValue("id", Guid.NewGuid());
            post.Parameters.AddWithValue("t", tenant);
            post.Parameters.AddWithValue("w", wallet);
            post.Parameters.AddWithValue("c", clearing);
            await post.ExecuteNonQueryAsync();
        }

        var rebuild = LedgerBookRepair.RebuildBalancesAsync(book.Owner, default);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        var waited = !rebuild.IsCompleted;
        await inFlight.CommitAsync();
        var rebuilt = await rebuild;

        waited.ShouldBeTrue();
        rebuilt.Rebuilt.ShouldHaveSingleItem().ShouldSatisfyAllConditions(r => r.Account.ShouldBe(wallet), r => r.Moved.ShouldBe((Int128)(-1)));
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
        (await new PostgresJournalStore(book.App).BalanceAsync(wallet, default)).ShouldBe(25_00);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_rebuild_refuses_to_give_a_wallet_a_negative_balance_and_changes_nothing()
    {
        await using var book = await FreshBookAsync("negative");
        var tenant = NewTenant();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, a, 10_00), default);
        await store.PostAsync(Fund("fund-b", tenant, b, 10_00), default);
        await TamperAsync(book.Owner, "DELETE FROM ledger_balances WHERE account = @a", ("a", AccountCode.Wallet(tenant, b, "GBP")));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = -500 WHERE account = @a", ("a", AccountCode.Wallet(tenant, a, "GBP")));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = 500 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a')",
            ("a", AccountCode.Clearing(tenant, "GBP")), ("t", tenant));
        var before = await CheckOf(book.App, tenant);
        before.Unbalanced.ShouldBeEmpty();

        var rebuild = await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default);

        rebuild.Succeeded.ShouldBeFalse();
        rebuild.Refusals.ShouldBe([$"the postings of {AccountCode.Wallet(tenant, a, "GBP")} add up to a negative balance, which that account may never hold"]);
        (await CheckOf(book.App, tenant)).ShouldBeEquivalentTo(before);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_balances WHERE account = @a", ("a", AccountCode.Wallet(tenant, b, "GBP")))).ShouldBe(0);
    }

    [RequiresLedgerPostgresFact]
    public async Task An_unbalanced_journal_stays_reported_until_the_owner_accepts_it_and_shows_again_when_its_lines_change()
    {
        await using var book = await FreshBookAsync("accept");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var clearing = AccountCode.Clearing(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a", ("a", clearing));
        var opsStore = new PostgresOpsStore(book.App);
        var ops = new OpsService(opsStore, TimeProvider.System);
        var check = new BookIntegrityCheck(new PostgresJournalStore(book.App), ops, TimeProvider.System);
        await check.RunAsync(default);

        await store.PostAsync(Journal.Create("take-back-7", tenant, "GBP", "incident", Now,
            [new(clearing, -7_00), new(AccountCode.CardReceivable(tenant, "GBP"), 7_00)]).Value, default);
        (await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default)).Refusals.ShouldBe(
            [$"the postings of {clearing} include journal fund-a of tenant {tenant}, which does not add up to zero; correct it with correct-journal first"]);
        (await store.BalanceAsync(clearing, default)).ShouldBe(-107_00);
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);
        await ResolveAsync(ops, opsStore, tenant, "journal:fund-a", "Took the 7.00 back with take-back-7.");
        (await check.RunAsync(default)).Opened.ShouldBe(1);
        (await CheckOf(book.App, tenant)).Unbalanced.ShouldHaveSingleItem().Sum.ShouldBe(7_00);

        (await Should.ThrowAsync<PostgresException>(() => LedgerBookRepair.AcceptJournalAsync(book.App, tenant, "fund-a", "quietly", default)))
            .SqlState.ShouldBe(InsufficientPrivilege);
        (await LedgerBookRepair.AcceptJournalAsync(book.Owner, tenant, "fund-a", " ", default)).Refusal.ShouldNotBeNull().ShouldContain("give the reason");
        (await LedgerBookRepair.AcceptJournalAsync(book.Owner, tenant, "take-back-7", "balanced", default)).Refusal.ShouldBe($"journal take-back-7 of tenant {tenant} adds up to zero, so there is nothing to accept");
        (await LedgerBookRepair.AcceptJournalAsync(book.Owner, tenant, "nowhere", "missing", default)).Refusal.ShouldBe($"tenant {tenant} has no journal nowhere");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Postgres:MigrationConnectionString"] = book.OwnerConnection }).Build();
        var output = new StringWriter();
        var exit = await LedgerRepairCommand.RunAsync(["accept-journal", tenant, "fund-a", "Incident", "42:", "line", "edited", "by", "+7.00,", "taken", "back", "by", "take-back-7"], configuration, output, default);

        exit.ShouldBe(2);
        output.ToString().ShouldContain($"accepted journal fund-a (");
        output.ToString().ShouldContain($"of tenant {tenant} with 2 lines adding up to +700; a change to its lines reports it again");
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_accepted_journals WHERE reason = 'Incident 42: line edited by +7.00, taken back by take-back-7' AND accepted_by = 'lab'")).ShouldBe(1);
        (await CheckOf(book.App, tenant)).ShouldSatisfyAllConditions(t => t.Unbalanced.ShouldBeEmpty(), t => t.Drifts.ShouldBe([new BalanceDrift(clearing, -107_00, -100_00)]));
        (await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default)).Rebuilt.ShouldHaveSingleItem().Moved.ShouldBe((Int128)7_00);
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
        await ResolveAsync(ops, opsStore, tenant, "journal:fund-a", "Accepted by the owner after take-back-7.");
        (await check.RunAsync(default)).Opened.ShouldBe(0);

        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount - 1 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE reference = 'fund-a')",
            ("a", wallet));

        (await CheckOf(book.App, tenant)).Unbalanced.ShouldHaveSingleItem().ShouldSatisfyAllConditions(j => j.Reference.ShouldBe("fund-a"), j => j.Sum.ShouldBe(6_99));
        (await check.RunAsync(default)).Opened.ShouldBe(2);
        (await opsStore.ListAsync(tenant, null, default)).Single(i => i.Subject == "journal:fund-a").Status.ShouldNotBe(OpsStatus.Resolved);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_rebuild_refuses_to_turn_an_edited_line_into_money_before_the_journal_is_corrected()
    {
        await using var book = await FreshBookAsync("mint");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a", ("a", wallet));
        var before = await CheckOf(book.App, tenant);
        before.Drifts.ShouldBe([new BalanceDrift(wallet, 100_00, 107_00)]);
        before.Unbalanced.ShouldHaveSingleItem().Sum.ShouldBe(7_00);

        var rebuild = await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default);

        rebuild.Succeeded.ShouldBeFalse();
        rebuild.Refusals.ShouldBe([$"the postings of {wallet} include journal fund-a of tenant {tenant}, which does not add up to zero; correct it with correct-journal first"]);
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);

        var output = new StringWriter();
        var exit = await LedgerRepairCommand.RunAsync(["repair-balances"], OwnerConfiguration(book), output, default);

        exit.ShouldBe(1);
        output.ToString().ShouldContain("outcome: refused, the transaction was rolled back and no balance changed");
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);
        (await CheckOf(book.App, tenant)).ShouldBeEquivalentTo(before);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_rebuild_refuses_an_account_whose_lines_lost_their_journal()
    {
        await using var book = await FreshBookAsync("orphan");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await store.PostAsync(Journal.Create("spend", tenant, "GBP", "spend", Now, [new(wallet, -40_00), new(AccountCode.Clearing(tenant, "GBP"), 40_00)]).Value, default);
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance + 1 WHERE account = @a", ("a", wallet));
        await TamperAsync(book.Owner, "DELETE FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a'", ("t", tenant));

        var rebuild = await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default);

        rebuild.Refusals.ShouldBe([$"the postings of {wallet} include lines whose journal is gone"]);
        (await store.BalanceAsync(wallet, default)).ShouldBe(60_01);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_rebuild_adds_no_balance_row_for_an_account_whose_postings_add_up_to_zero()
    {
        await using var book = await FreshBookAsync("zero");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 10_00), default);
        await store.PostAsync(Journal.Create("spend", tenant, "GBP", "spend", Now, [new(wallet, -10_00), new(AccountCode.Clearing(tenant, "GBP"), 10_00)]).Value, default);
        await TamperAsync(book.Owner, "DELETE FROM ledger_balances WHERE account = @a", ("a", wallet));
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();

        var rebuild = await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default);

        rebuild.Succeeded.ShouldBeTrue();
        rebuild.Rebuilt.ShouldBeEmpty();
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_balances WHERE account = @a", ("a", wallet))).ShouldBe(0);
    }

    [RequiresLedgerPostgresFact]
    public async Task Correct_journal_takes_an_edited_line_back_into_suspense_without_ever_moving_the_balance_the_customer_spends()
    {
        await using var book = await FreshBookAsync("correct");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var clearing = AccountCode.Clearing(tenant, "GBP");
        var suspense = AccountCode.Suspense(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a", ("a", wallet));
        var opsStore = new PostgresOpsStore(book.App);
        var ops = new OpsService(opsStore, TimeProvider.System);
        var check = new BookIntegrityCheck(new PostgresJournalStore(book.App), ops, TimeProvider.System);
        (await check.RunAsync(default)).Opened.ShouldBe(2);

        (await Should.ThrowAsync<PostgresException>(() => LedgerBookRepair.CorrectJournalAsync(book.App, tenant, "fund-a", wallet, "quietly", TimeProvider.System, default)))
            .SqlState.ShouldBe(InsufficientPrivilege);

        var output = new StringWriter();
        var exit = await LedgerRepairCommand.RunAsync(["correct-journal", tenant, "fund-a", wallet, "Incident", "42:", "line", "edited", "by", "+7.00"], OwnerConfiguration(book), output, default);

        exit.ShouldBe(0);
        var text = output.ToString();
        text.ShouldContain($"booked correction:fund-a: -700 on {wallet} and +700 on {suspense}");
        text.ShouldContain($"  account {wallet}: the stored balance already matched its postings and did not move");
        text.ShouldContain($"  account {suspense}: had no balance row, so one was added from its postings");
        text.ShouldContain($"accepted journal fund-a (");
        text.ShouldContain($"of tenant {tenant} with 2 lines adding up to +700, corrected by correction:fund-a; a change to its lines reports it again");
        text.ShouldContain("outcome: clean");
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);
        (await store.BalanceAsync(suspense, default)).ShouldBe(7_00);
        (await store.BalanceAsync(clearing, default)).ShouldBe(-100_00);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_accepted_journals WHERE reason = 'Incident 42: line edited by +7.00 (corrected by correction:fund-a)' AND accepted_by = 'lab'")).ShouldBe(1);
        (await store.ByReferenceAsync(tenant, "correction:fund-a", default)).ShouldNotBeNull().Postings.ShouldBe([new Posting(wallet, -7_00), new Posting(suspense, 7_00)]);
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
        foreach (var item in (await opsStore.ListAsync(tenant, null, default)).Where(i => i.Status != OpsStatus.Resolved))
        {
            await ResolveAsync(ops, opsStore, tenant, item.Subject, "Corrected by the owner with correct-journal.");
        }

        (await check.RunAsync(default)).Opened.ShouldBe(0);

        var again = new StringWriter();
        (await LedgerRepairCommand.RunAsync(["correct-journal", tenant, "fund-a", wallet, "again"], OwnerConfiguration(book), again, default)).ShouldBe(1);
        again.ToString().ShouldContain($"refused: journal fund-a of tenant {tenant} was already accepted with the lines it has now");
        (await store.BalanceAsync(suspense, default)).ShouldBe(7_00);
    }

    [RequiresLedgerPostgresFact]
    public async Task Correct_journal_brings_back_a_balance_edited_along_with_its_line_and_records_money_taken_away_as_negative_suspense()
    {
        await using var book = await FreshBookAsync("taken");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var suspense = AccountCode.Suspense(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount - 300 WHERE account = @a", ("a", wallet));
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance - 300 WHERE account = @a", ("a", wallet));
        (await CheckOf(book.App, tenant)).Drifts.ShouldBeEmpty();

        var (corrected, refusal) = await LedgerBookRepair.CorrectJournalAsync(book.Owner, tenant, "fund-a", wallet, "Incident 43", TimeProvider.System, default);

        refusal.ShouldBeNull();
        corrected.ShouldNotBeNull().TakenBack.ShouldBe(3_00);
        corrected.Balances.ShouldBe([new RebuiltBalance(wallet, tenant, 97_00, tenant, 100_00), new RebuiltBalance(suspense, null, null, tenant, -3_00)]);
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);
        (await store.BalanceAsync(suspense, default)).ShouldBe(-3_00);
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
    }

    [RequiresLedgerPostgresFact]
    public async Task Correct_journal_refuses_what_it_cannot_vouch_for_and_changes_nothing()
    {
        await using var book = await FreshBookAsync("refuse");
        var tenant = NewTenant();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var wallet = AccountCode.Wallet(tenant, a, "GBP");
        var spent = AccountCode.Wallet(tenant, c, "GBP");
        var clearing = AccountCode.Clearing(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, a, 5_00), default);
        await store.PostAsync(Fund("fund-a2", tenant, a, 1_00), default);
        await store.PostAsync(Fund("fund-b", tenant, b, 5_00), default);
        await store.PostAsync(Fund("fund-c", tenant, b, 1_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a')",
            ("a", clearing), ("t", tenant));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 1 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-b')",
            ("a", AccountCode.Wallet(tenant, b, "GBP")), ("t", tenant));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 2 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-c')",
            ("a", AccountCode.Wallet(tenant, b, "GBP")), ("t", tenant));
        await store.PostAsync(Fund("fund-d", tenant, c, 5_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 800 WHERE account = @a", ("a", spent));
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance + 800 WHERE account = @a", ("a", spent));
        await store.PostAsync(Journal.Create("spend-d", tenant, "GBP", "spend", Now, [new(spent, -10_00), new(clearing, 10_00)]).Value, default);
        var before = await CheckOf(book.App, tenant);

        async Task<string?> Refused(string reference, string account, string reason = "incident") =>
            (await LedgerBookRepair.CorrectJournalAsync(book.Owner, tenant, reference, account, reason, TimeProvider.System, default)).Refusal;

        (await Refused("fund-a", wallet, " ")).ShouldBe("give the reason for the correction, naming the incident");
        (await Refused("nowhere", wallet)).ShouldBe($"tenant {tenant} has no journal nowhere");
        (await Refused("fund-a2", wallet)).ShouldBe($"journal fund-a2 of tenant {tenant} adds up to zero, so there is nothing to correct");
        (await Refused("fund-a", AccountCode.Wallet(tenant, b, "GBP"))).ShouldBe($"journal fund-a of tenant {tenant} has no line on {AccountCode.Wallet(tenant, b, "GBP")}; name the account whose line was changed");
        (await Refused("fund-a", wallet)).ShouldBe(
            $"the line of journal fund-a that was changed is on {clearing}, whose postings drift from the stored balance by the journal's 700, not on {wallet}; name that account");
        (await Refused("fund-d", spent)).ShouldBe($"the postings of {spent} would add up to a negative balance after the correction, which that account may never hold");
        (await Refused("fund-b", AccountCode.Wallet(tenant, b, "GBP"))).ShouldBe(
            $"the postings of {AccountCode.Wallet(tenant, b, "GBP")} include journal fund-c of tenant {tenant}, which does not add up to zero; correct it with correct-journal first");

        var output = new StringWriter();
        (await LedgerRepairCommand.RunAsync(["correct-journal", tenant, "fund-a", wallet, "incident"], OwnerConfiguration(book), output, default)).ShouldBe(1);
        output.ToString().ShouldContain("outcome: refused, the transaction was rolled back and nothing was booked");
        (await CheckOf(book.App, tenant)).ShouldBeEquivalentTo(before);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_journals WHERE reference LIKE 'correction:%'")).ShouldBe(0);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_accepted_journals")).ShouldBe(0);
    }

    [RequiresLedgerPostgresFact]
    public async Task Correct_journal_takes_the_difference_off_the_account_whose_line_was_changed_and_never_off_a_customer_who_did_not_get_it()
    {
        await using var book = await FreshBookAsync("which");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var clearing = AccountCode.Clearing(tenant, "GBP");
        var suspense = AccountCode.Suspense(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a", ("a", clearing));
        (await CheckOf(book.App, tenant)).Drifts.ShouldBe([new BalanceDrift(clearing, -100_00, -93_00)]);

        var (wrong, refusal) = await LedgerBookRepair.CorrectJournalAsync(book.Owner, tenant, "fund-a", wallet, "Incident 45", TimeProvider.System, default);

        wrong.ShouldBeNull();
        refusal.ShouldBe($"the line of journal fund-a that was changed is on {clearing}, whose postings drift from the stored balance by the journal's 700, not on {wallet}; name that account");
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_journals WHERE reference LIKE 'correction:%'")).ShouldBe(0);

        var (corrected, none) = await LedgerBookRepair.CorrectJournalAsync(book.Owner, tenant, "fund-a", clearing, "Incident 45", TimeProvider.System, default);

        none.ShouldBeNull();
        corrected.ShouldNotBeNull().Balances.ShouldBe([new RebuiltBalance(clearing, tenant, -100_00, tenant, -100_00), new RebuiltBalance(suspense, null, null, tenant, 7_00)]);
        (await store.BalanceAsync(wallet, default)).ShouldBe(100_00);
        (await store.BalanceAsync(clearing, default)).ShouldBe(-100_00);
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
    }

    [RequiresLedgerPostgresFact]
    public async Task Two_journals_edited_on_one_wallet_are_corrected_together_and_the_wallet_the_customer_spends_never_moves()
    {
        await using var book = await FreshBookAsync("shared");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var suspense = AccountCode.Suspense(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await store.PostAsync(Fund("fund-b", tenant, customer, 50_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a')",
            ("a", wallet), ("t", tenant));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 300 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-b')",
            ("a", wallet), ("t", tenant));
        (await CheckOf(book.App, tenant)).Drifts.ShouldBe([new BalanceDrift(wallet, 150_00, 160_00)]);

        var alone = new StringWriter();
        (await LedgerRepairCommand.RunAsync(["correct-journal", tenant, "fund-a", wallet, "Incident 46"], OwnerConfiguration(book), alone, default)).ShouldBe(1);
        alone.ToString().ShouldContain($"the postings of {wallet} include journal fund-b of tenant {tenant}, which does not add up to zero");
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_journals WHERE reference LIKE 'correction:%'")).ShouldBe(0);

        var output = new StringWriter();
        var exit = await LedgerRepairCommand.RunAsync(["correct-journal", tenant, "fund-a", wallet, "fund-b", wallet, "Incident", "46"], OwnerConfiguration(book), output, default);

        exit.ShouldBe(0);
        var text = output.ToString();
        text.ShouldContain($"booked correction:fund-a: -700 on {wallet} and +700 on {suspense}");
        text.ShouldContain($"booked correction:fund-b: -300 on {wallet} and +300 on {suspense}");
        text.ShouldContain($"  account {wallet}: the stored balance already matched its postings and did not move");
        text.ShouldContain("corrected by correction:fund-a");
        text.ShouldContain("corrected by correction:fund-b");
        text.ShouldContain("outcome: clean");
        (await store.BalanceAsync(wallet, default)).ShouldBe(150_00);
        (await store.BalanceAsync(suspense, default)).ShouldBe(10_00);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_accepted_journals WHERE reason = 'Incident 46 (corrected by correction:fund-a)'")).ShouldBe(1);
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_accepted_journals WHERE reason = 'Incident 46 (corrected by correction:fund-b)'")).ShouldBe(1);
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
        (await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default)).Rebuilt.ShouldBeEmpty();
        (await store.BalanceAsync(wallet, default)).ShouldBe(150_00);
    }

    [RequiresLedgerPostgresFact]
    public async Task Accept_journal_refuses_an_edit_that_a_rebuild_would_hand_to_a_customer_so_no_command_turns_it_into_money()
    {
        await using var book = await FreshBookAsync("vouch");
        var tenant = NewTenant();
        var (customer, other, paid) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var single = AccountCode.Wallet(tenant, other, "GBP");
        var kept = AccountCode.Wallet(tenant, paid, "GBP");
        var suspense = AccountCode.Suspense(tenant, "GBP");
        var store = new PostgresJournalStore(book.App);
        await store.PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await store.PostAsync(Fund("fund-b", tenant, customer, 50_00), default);
        await store.PostAsync(Fund("fund-c", tenant, other, 20_00), default);
        await store.PostAsync(Fund("fund-d", tenant, paid, 10_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a')",
            ("a", wallet), ("t", tenant));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 300 WHERE account = @a AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-b')",
            ("a", wallet), ("t", tenant));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 500 WHERE account = @a", ("a", single));
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 200 WHERE account = @a", ("a", kept));
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance + 200 WHERE account = @a", ("a", kept));

        var output = new StringWriter();
        (await LedgerRepairCommand.RunAsync(["accept-journal", tenant, "fund-a", "Incident", "47"], OwnerConfiguration(book), output, default)).ShouldBe(1);
        output.ToString().ShouldContain($"refused: accepting journal fund-a of tenant {tenant} would let a rebuild move {wallet} by +1000");
        output.ToString().ShouldContain("outcome: refused, nothing was recorded");
        (await LedgerBookRepair.AcceptJournalAsync(book.Owner, tenant, "fund-c", "Incident 47", default)).Refusal
            .ShouldBe($"accepting journal fund-c of tenant {tenant} would let a rebuild move {single} by +500, money a customer would spend or lose on the reason's word alone; take the difference into suspense with correct-journal instead");
        (await ScalarAsync(book.Owner, "SELECT COUNT(*) FROM ledger_accepted_journals")).ShouldBe(0);

        (await LedgerBookRepair.CorrectJournalAsync(book.Owner, tenant, "fund-b", wallet, "Incident 47", TimeProvider.System, default)).Refusal.ShouldNotBeNull();
        (await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default)).Succeeded.ShouldBeFalse();
        (await store.BalanceAsync(wallet, default)).ShouldBe(150_00);
        (await store.BalanceAsync(single, default)).ShouldBe(20_00);

        (await LedgerBookRepair.AcceptJournalAsync(book.Owner, tenant, "fund-d", "Incident 47: the customer was paid the 2.00 and keeps it", default)).Accepted.ShouldNotBeNull();
        (await LedgerRepairCommand.RunAsync(["correct-journal", tenant, "fund-a", wallet, "fund-b", wallet, "fund-c", single, "Incident", "47"], OwnerConfiguration(book), new StringWriter(), default))
            .ShouldBe(0);
        (await LedgerBookRepair.RebuildBalancesAsync(book.Owner, default)).Rebuilt.ShouldBeEmpty();
        (await store.BalanceAsync(wallet, default)).ShouldBe(150_00);
        (await store.BalanceAsync(single, default)).ShouldBe(20_00);
        (await store.BalanceAsync(kept, default)).ShouldBe(12_00);
        (await store.BalanceAsync(suspense, default)).ShouldBe(15_00);
        (await CheckOf(book.App, tenant)).Clean.ShouldBeTrue();
    }

    [RequiresLedgerPostgresFact]
    public async Task An_accepted_journal_rewritten_into_lines_that_spell_the_same_text_is_reported_again()
    {
        await using var book = await FreshBookAsync("spell");
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(tenant, customer, "GBP");
        var clearing = AccountCode.Clearing(tenant, "GBP");
        await new PostgresJournalStore(book.App).PostAsync(Fund("fund-a", tenant, customer, 100_00), default);
        await TamperAsync(book.Owner, "UPDATE ledger_postings SET amount = amount + 700 WHERE account = @a", ("a", wallet));
        await TamperAsync(book.Owner, "UPDATE ledger_balances SET balance = balance + 700 WHERE account = @a", ("a", wallet));
        (await LedgerBookRepair.AcceptJournalAsync(book.Owner, tenant, "fund-a", "Incident 44", default)).Accepted.ShouldNotBeNull();
        (await CheckOf(book.App, tenant)).Unbalanced.ShouldBeEmpty();

        await TamperAsync(book.Owner, """
            DELETE FROM ledger_postings WHERE line = 1 AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a');
            UPDATE ledger_postings SET account = @w || ':10700,1:' || @c, amount = -10000 WHERE line = 0 AND journal_id = (SELECT id FROM ledger_journals WHERE tenant_id = @t AND reference = 'fund-a');
            """, ("t", tenant), ("w", wallet), ("c", clearing));

        (await CheckOf(book.App, tenant)).Unbalanced.ShouldHaveSingleItem().ShouldSatisfyAllConditions(j => j.Reference.ShouldBe("fund-a"), j => j.Sum.ShouldBe(-100_00), j => j.Lines.ShouldBe(1));
    }

    private static IConfiguration OwnerConfiguration(Book book) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Postgres:MigrationConnectionString"] = book.OwnerConnection }).Build();

    private Task<TenantBookCheck> CheckOf(string tenant) => CheckOf(db.App, tenant);

    private static async Task<TenantBookCheck> CheckOf(NpgsqlDataSource source, string tenant) =>
        (await new PostgresJournalStore(source).VerifyAsync(default)).Single(t => t.TenantId == tenant);

    /// <summary>A database and an application role of the test's own, for a test that changes the whole book or the role itself.</summary>
    private sealed class Book(NpgsqlDataSource owner, NpgsqlDataSource app, string database, string role, string password) : IAsyncDisposable
    {
        public NpgsqlDataSource Owner { get; } = owner;

        public NpgsqlDataSource App { get; } = app;

        public string Database { get; } = database;

        public string Role { get; } = role;

        public string OwnerConnection => LedgerDatabase.Connection(Database, "lab", "lab");

        public LedgerAppRole AppRole => new(Role, password);

        public async ValueTask DisposeAsync()
        {
            await Owner.DisposeAsync();
            await App.DisposeAsync();
        }
    }

    private async Task<Book> FreshBookAsync(string name)
    {
        var database = $"{db.Name}_{name}";
        var role = $"{db.AppRole}_{name}";
        var password = Guid.NewGuid().ToString("N");
        await db.CreateDatabaseAsync(database);
        db.Track(role);
        var owner = NpgsqlDataSource.Create(LedgerDatabase.Connection(database, "lab", "lab"));
        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, password), default)).Violations.ShouldBeEmpty();
        return new Book(owner, NpgsqlDataSource.Create(LedgerDatabase.Connection(database, role, password)), database, role, password);
    }

    private static async Task<OpsItem> ResolveAsync(OpsService ops, PostgresOpsStore store, string tenant, string subject, string resolution)
    {
        var item = (await store.ListAsync(tenant, null, default)).Single(i => i.Subject == subject);
        if (item.Status != OpsStatus.InProgress)
        {
            (await ops.AssignAsync(tenant, item.Id, "ana", "ana", default)).IsSuccess.ShouldBeTrue();
        }

        return (await ops.ResolveAsync(tenant, item.Id, resolution, "ana", default)).Value;
    }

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
