using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Row level security on the ledger, checked against Postgres itself: every statement here that reads or writes the book runs as the
/// service's least-privilege role, most of them with no WHERE on the tenant at all, so whatever keeps the tenants apart is the database.
/// </summary>
public sealed class RowLevelSecurityTests(LedgerDatabase db) : IClassFixture<LedgerDatabase>
{
    private const string InsufficientPrivilege = "42501";

    private static readonly AuthSettings Settings = new(new string('r', 48));
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static string NewTenant() => "t" + Guid.NewGuid().ToString("N")[..8];

    private static Journal Fund(string reference, string tenant, Guid customer, long amount) =>
        Books.FundWallet(reference, tenant, customer, "GBP", amount, Now).Value;

    /// <summary>A tenant with one funded wallet, one transfer between two wallets and one ops item, all written by the service's role.</summary>
    private static async Task<(string Tenant, Guid Customer, Guid JournalId, OpsItem Item)> SeedAsync(NpgsqlDataSource app)
    {
        var tenant = NewTenant();
        var customer = Guid.NewGuid();
        var store = new PostgresJournalStore(app);
        var fund = Fund("fund", tenant, customer, 50_00);
        (await store.PostAsync(fund, default)).Value.ShouldBe(PostOutcome.Posted);
        var move = Journal.Create("move", tenant, "GBP", "move", Now,
            [new(AccountCode.Wallet(tenant, customer, "GBP"), -10_00), new(AccountCode.Wallet(tenant, Guid.NewGuid(), "GBP"), 10_00)]).Value;
        (await store.PostAsync(move, default)).Value.ShouldBe(PostOutcome.Posted);
        var item = OpsItem.Open(tenant, BookIntegrityKinds.BalanceDrift, "subject", "detail", Now);
        (await new PostgresOpsStore(app).TryInsertAsync(item, default)).ShouldBeTrue();
        return (tenant, customer, fund.Id, item);
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await source.OpenConnectionAsync();
        return await CountAsync(connection, null, sql, parameters);
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> TenantsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        var tenants = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tenants.Add(reader.GetString(0));
        }

        return tenants;
    }

    private static readonly string[] Book = ["ledger_journals", "ledger_postings", "ledger_balances", "ledger_ops_items"];

    [RequiresLedgerPostgresFact]
    public async Task Without_a_tenant_the_service_role_sees_no_row_of_the_book_or_the_ops_queue()
    {
        await SeedAsync(db.App);
        await SeedAsync(db.App);

        foreach (var table in Book)
        {
            (await CountAsync(db.Owner, $"SELECT COUNT(*) FROM {table}")).ShouldBeGreaterThan(0, table);
            (await CountAsync(db.App, $"SELECT COUNT(*) FROM {table}")).ShouldBe(0, table);
        }

        (await CountAsync(db.App, "SELECT COALESCE(SUM(balance), 0) FROM ledger_balances")).ShouldBe(0);
    }

    [RequiresLedgerPostgresFact]
    public async Task A_select_without_a_tenant_filter_returns_only_the_tenant_the_transaction_names_and_the_name_ends_with_it()
    {
        var mine = await SeedAsync(db.App);
        var other = await SeedAsync(db.App);

        await using var connection = await db.App.OpenConnectionAsync();
        await using (var transaction = await LedgerTenantSession.BeginAsync(connection, mine.Tenant, default))
        {
            (await TenantsAsync(connection, transaction, "SELECT DISTINCT tenant_id FROM ledger_journals")).ShouldBe([mine.Tenant]);
            (await TenantsAsync(connection, transaction, "SELECT DISTINCT split_part(account, ':', 1) FROM ledger_postings")).ShouldBe([mine.Tenant]);
            (await TenantsAsync(connection, transaction, "SELECT DISTINCT tenant_id FROM ledger_balances")).ShouldBe([mine.Tenant]);
            (await TenantsAsync(connection, transaction, "SELECT DISTINCT tenant_id FROM ledger_ops_items")).ShouldBe([mine.Tenant]);
            (await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_journals")).ShouldBe(2);
            (await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_postings")).ShouldBe(4);
            (await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_postings WHERE journal_id IN (SELECT id FROM ledger_journals)")).ShouldBe(4);
            (await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_ops_items WHERE id = @id", ("id", other.Item.Id))).ShouldBe(0);
            (await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_postings WHERE journal_id = @id", ("id", other.JournalId))).ShouldBe(0);
            await transaction.CommitAsync();
        }

        foreach (var table in Book)
        {
            (await CountAsync(connection, null, $"SELECT COUNT(*) FROM {table}")).ShouldBe(0, table);
        }
    }

    public static TheoryData<string> CrossTenantWrites =>
    [
        "a journal of the other tenant",
        "a balance row of the other tenant",
        "an ops item of the other tenant",
        "a posting on the other tenant's account",
        "a posting of its own account on the other tenant's journal",
        "its own ops item handed to the other tenant",
    ];

    [RequiresLedgerPostgresTheory]
    [MemberData(nameof(CrossTenantWrites))]
    public async Task Postgres_refuses_a_write_for_another_tenant_even_when_the_statement_names_it(string write)
    {
        var mine = await SeedAsync(db.App);
        var other = await SeedAsync(db.App);
        var (sql, parameters) = write switch
        {
            "a journal of the other tenant" => (
                "INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, 'forged', @t, 'GBP', 'forged', now())",
                new (string, object)[] { ("id", Guid.NewGuid()), ("t", other.Tenant) }),
            "a balance row of the other tenant" => (
                "INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, 1)",
                [("a", AccountCode.Wallet(other.Tenant, Guid.NewGuid(), "GBP")), ("t", other.Tenant)]),
            "an ops item of the other tenant" => (
                "INSERT INTO ledger_ops_items (id, tenant_id, status, due_at, version, body) VALUES (@id, @t, 0, now(), 1, '{}')",
                [("id", Guid.NewGuid()), ("t", other.Tenant)]),
            "a posting on the other tenant's account" => (
                "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@j, 9, @a, 1)",
                [("j", mine.JournalId), ("a", AccountCode.Wallet(other.Tenant, other.Customer, "GBP"))]),
            "a posting of its own account on the other tenant's journal" => (
                "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@j, 9, @a, 1)",
                [("j", other.JournalId), ("a", AccountCode.Wallet(mine.Tenant, mine.Customer, "GBP"))]),
            "its own ops item handed to the other tenant" => (
                "UPDATE ledger_ops_items SET tenant_id = @t WHERE id = @id",
                [("id", mine.Item.Id), ("t", other.Tenant)]),
            _ => throw new ArgumentOutOfRangeException(nameof(write)),
        };
        var before = await CountAsync(db.Owner, "SELECT COUNT(*) FROM ledger_postings");

        await using var connection = await db.App.OpenConnectionAsync();
        await using var transaction = await LedgerTenantSession.BeginAsync(connection, mine.Tenant, default);
        var refused = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(connection, transaction, sql, parameters));

        refused.SqlState.ShouldBe(InsufficientPrivilege);
        refused.MessageText.ShouldContain("row-level security policy");
        await transaction.RollbackAsync();
        (await CountAsync(db.Owner, "SELECT COUNT(*) FROM ledger_postings")).ShouldBe(before);
        (await CountAsync(db.Owner, "SELECT COUNT(*) FROM ledger_ops_items WHERE id = @id AND tenant_id = @t", ("id", mine.Item.Id), ("t", mine.Tenant))).ShouldBe(1);
    }

    [RequiresLedgerPostgresFact]
    public async Task An_update_aimed_at_another_tenant_reaches_no_row()
    {
        var mine = await SeedAsync(db.App);
        var other = await SeedAsync(db.App);
        var wallet = AccountCode.Wallet(other.Tenant, other.Customer, "GBP");

        await using var connection = await db.App.OpenConnectionAsync();
        await using (var transaction = await LedgerTenantSession.BeginAsync(connection, mine.Tenant, default))
        {
            (await ExecuteAsync(connection, transaction, "UPDATE ledger_balances SET balance = balance + 1000000 WHERE account = @a", ("a", wallet))).ShouldBe(0);
            (await ExecuteAsync(connection, transaction, "UPDATE ledger_balances SET balance = balance + 1000000 WHERE tenant_id = @t", ("t", other.Tenant))).ShouldBe(0);
            (await ExecuteAsync(connection, transaction, "UPDATE ledger_ops_items SET version = version + 1 WHERE id = @id", ("id", other.Item.Id))).ShouldBe(0);
            await transaction.CommitAsync();
        }

        (await CountAsync(db.Owner, "SELECT balance FROM ledger_balances WHERE account = @a", ("a", wallet))).ShouldBe(40_00);
        (await CountAsync(db.Owner, "SELECT version FROM ledger_ops_items WHERE id = @id", ("id", other.Item.Id))).ShouldBe(1);
    }

    [RequiresLedgerPostgresFact]
    public async Task Every_store_the_service_uses_works_for_each_tenant_and_sees_only_that_tenant()
    {
        var tenants = new[] { await SeedAsync(db.App), await SeedAsync(db.App), await SeedAsync(db.App) };
        var store = new PostgresJournalStore(db.App);
        var ops = new PostgresOpsStore(db.App);
        var service = new OpsService(ops, TimeProvider.System);

        foreach (var (tenant, customer, journalId, item) in tenants)
        {
            var wallet = AccountCode.Wallet(tenant, customer, "GBP");
            (await store.BalanceAsync(wallet, default)).ShouldBe(40_00);
            (await store.JournalsAsync(wallet, default)).Select(j => j.Reference).ShouldBe(["fund", "move"]);
            (await store.ByReferenceAsync(tenant, "fund", default))!.Id.ShouldBe(journalId);
            (await store.BalancesAsync(tenant, default)).Keys.ShouldAllBe(a => a.StartsWith(tenant + ":", StringComparison.Ordinal));
            (await store.BalancesFromPostingsAsync(tenant, default)).OrderBy(b => b.Key, StringComparer.Ordinal)
                .ShouldBe((await store.BalancesAsync(tenant, default)).OrderBy(b => b.Key, StringComparer.Ordinal));
            (await ops.ListAsync(tenant, null, default)).Single().Id.ShouldBe(item.Id);
            (await ops.GetAsync(tenant, item.Id, default))!.TenantId.ShouldBe(tenant);
            (await service.AssignAsync(tenant, item.Id, "ana", "ana", default)).IsSuccess.ShouldBeTrue();
        }

        var (first, _, _, firstItem) = tenants[0];
        var (second, secondCustomer, _, _) = tenants[1];
        (await ops.GetAsync(second, firstItem.Id, default)).ShouldBeNull();
        (await service.ResolveAsync(second, firstItem.Id, "not mine", "ana", default)).Error.ShouldBe(OpsErrors.NotFound);
        (await store.ByReferenceAsync(second, "fund", default))!.TenantId.ShouldBe(second);
        (await store.BalanceAsync(AccountCode.Wallet(second, secondCustomer, "GBP"), default)).ShouldBe(40_00);

        var checks = await store.VerifyAsync(default);
        foreach (var (tenant, _, _, _) in tenants)
        {
            var check = checks.Single(c => c.TenantId == tenant);
            check.Journals.ShouldBe(2);
            check.Accounts.ShouldBe(3);
            check.Drifts.ShouldBeEmpty();
            check.Unbalanced.ShouldBeEmpty();
        }

        checks.Select(c => c.TenantId).ShouldContain(first);
    }

    [RequiresLedgerPostgresFact]
    public async Task The_ledger_api_books_and_reads_money_for_two_tenants_as_the_service_role()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Postgres:ConnectionString", db.AppConnection)
            .UseSetting("Postgres:ApplySchemaOnStartup", "false")
            .UseSetting("Holds:ExpiryWorker", "false")
            .UseSetting("Ledger:Idempotency:Sweeper", "false")
            .UseSetting("Ledger:Integrity:Worker", "false"));
        using var client = factory.CreateClient();

        foreach (var (tenant, currency, amount) in new[] { ("uk", "GBP", 31_00L), ("us", "USD", 47_00L) })
        {
            var customer = Guid.NewGuid();
            var token = new TokenIssuer(Settings, TimeProvider.System).Issue("bank", LabRoles.Service, TimeSpan.FromMinutes(5), tenant).Value;
            using var fund = new HttpRequestMessage(HttpMethod.Post, "/wallets/fund") { Content = JsonContent.Create(new FundWalletRequest(customer, currency, amount)) };
            fund.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            fund.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var funded = await client.SendAsync(fund);
            funded.StatusCode.ShouldBe(HttpStatusCode.Created, await funded.Content.ReadAsStringAsync());

            using var read = new HttpRequestMessage(HttpMethod.Get, $"/wallets/{customer}/{currency}/statement");
            read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var statement = (await (await client.SendAsync(read)).Content.ReadFromJsonAsync<JournalsResponse>())!;

            statement.BalanceMinor.ShouldBe(amount);
            statement.Journals.Count.ShouldBe(1);
            (await CountAsync(db.Owner, "SELECT balance FROM ledger_balances WHERE account = @a AND tenant_id = @t",
                ("a", AccountCode.Wallet(tenant, customer, currency)), ("t", tenant))).ShouldBe(amount);
            (await CountAsync(db.Owner, "SELECT COUNT(*) FROM ledger_tenants WHERE tenant_id = @t", ("t", tenant))).ShouldBe(1);
        }
    }

    [RequiresLedgerPostgresFact]
    public async Task The_migration_turns_row_level_security_on_over_a_book_with_data_and_registers_its_tenants()
    {
        var name = $"{db.Name}_rls_legacy";
        var role = $"{db.AppRole}_rls";
        await db.CreateDatabaseAsync(name);
        db.Track(role);
        await using var owner = NpgsqlDataSource.Create(LedgerDatabase.Connection(name, "lab", "lab"));
        await PostgresJournalStore.EnsureAsync(owner, default);
        await PostgresOpsStore.EnsureAsync(owner, default);
        await PostgresFundHoldSchedule.EnsureAsync(owner, default);
        await PostgresLedgerIdempotencyStore.EnsureAsync(owner, default);
        var (posted, queued) = (NewTenant(), NewTenant());
        var customer = Guid.NewGuid();
        await new PostgresJournalStore(owner).PostAsync(Fund("before-rls", posted, customer, 42_00), default);
        await new PostgresOpsStore(owner).TryInsertAsync(OpsItem.Open(queued, BookIntegrityKinds.BalanceDrift, "s", "d", Now), default);
        await using (var legacy = owner.CreateCommand("DROP TABLE ledger_tenants"))
        {
            await legacy.ExecuteNonQueryAsync();
        }

        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "rls-password"), default)).Violations.ShouldBeEmpty();
        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "rls-password"), default)).Violations.ShouldBeEmpty();

        (await CountAsync(owner, "SELECT COUNT(*) FROM ledger_tenants WHERE tenant_id IN (@a, @b)", ("a", posted), ("b", queued))).ShouldBe(2);
        (await CountAsync(owner, "SELECT COUNT(*) FROM pg_class WHERE relname = ANY (@t) AND relrowsecurity AND relforcerowsecurity", ("t", Book))).ShouldBe(4);
        (await CountAsync(owner, "SELECT COUNT(*) FROM pg_policy WHERE polname = @p", ("p", LedgerRowSecurity.Policy))).ShouldBe(4);
        await using var app = NpgsqlDataSource.Create(LedgerDatabase.Connection(name, role, "rls-password"));
        (await CountAsync(app, "SELECT COUNT(*) FROM ledger_journals")).ShouldBe(0);
        (await new PostgresJournalStore(app).BalanceAsync(AccountCode.Wallet(posted, customer, "GBP"), default)).ShouldBe(42_00);
        (await new PostgresOpsStore(app).ListAsync(queued, null, default)).Count.ShouldBe(1);
        (await new PostgresJournalStore(app).VerifyAsync(default)).Single(c => c.TenantId == posted).Journals.ShouldBe(1);
        await using var connection = await app.OpenConnectionAsync();
        (await LedgerPrivileges.ViolationsAsync(connection, null, role, default)).ShouldBeEmpty();
    }

    public static TheoryData<string, string, bool> WeakenedRowSecurity => new()
    {
        { "ALTER TABLE ledger_postings DISABLE ROW LEVEL SECURITY", "row level security is off on ledger_postings", true },
        { "ALTER TABLE ledger_journals NO FORCE ROW LEVEL SECURITY", "row level security is not forced on ledger_journals", true },
        { "ALTER POLICY ledger_tenant_isolation ON ledger_balances USING (true)", "ledger_balances has no ledger_tenant_isolation policy", true },
        { "ALTER POLICY ledger_tenant_isolation ON ledger_ops_items WITH CHECK (true)", "ledger_ops_items has no ledger_tenant_isolation policy", true },
        { "CREATE POLICY open_door ON ledger_journals USING (true)", "ledger_journals must carry exactly one policy", false },
        { "ALTER POLICY ledger_tenant_isolation ON ledger_balances USING (tenant_id <> NULLIF(current_setting('lab.tenant', true), ''))", "ledger_balances has no ledger_tenant_isolation policy", true },
        { "ALTER POLICY ledger_tenant_isolation ON ledger_journals USING (tenant_id IS DISTINCT FROM NULLIF(current_setting('lab.tenant', true), ''))", "ledger_journals has no ledger_tenant_isolation policy", true },
        { "ALTER POLICY ledger_tenant_isolation ON ledger_postings WITH CHECK (split_part(account, ':', 1) = NULLIF(current_setting('lab.tenant', true), ''))", "ledger_postings has no ledger_tenant_isolation policy", true },
    };

    [RequiresLedgerPostgresFact]
    public async Task The_policies_the_migration_writes_read_back_exactly_as_the_startup_check_expects()
    {
        await using var connection = await db.Owner.OpenConnectionAsync();
        foreach (var (table, _, expectedUsing, expectedCheck) in LedgerRowSecurity.Tables)
        {
            await using var command = new NpgsqlCommand(
                "SELECT pg_get_expr(polqual, polrelid), pg_get_expr(polwithcheck, polrelid) FROM pg_policy WHERE polrelid = to_regclass(@t) AND polname = @p",
                connection);
            command.Parameters.AddWithValue("t", table);
            command.Parameters.AddWithValue("p", LedgerRowSecurity.Policy);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue(table);
            LedgerRowSecurity.Normalize(reader.GetString(0)).ShouldBe(LedgerRowSecurity.Normalize(expectedUsing), table);
            LedgerRowSecurity.Normalize(reader.GetString(1)).ShouldBe(LedgerRowSecurity.Normalize(expectedCheck), table);
        }
    }

    [RequiresLedgerPostgresFact]
    public async Task An_owner_that_is_not_a_superuser_migrates_a_book_with_data_and_is_refused_the_repair_commands_it_could_not_see_through()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var name = $"{db.Name}_o{suffix}";
        var ownerRole = $"ledger_owner_{suffix}";
        var role = $"{db.AppRole}_o{suffix}";
        db.Track(role);
        db.Track(ownerRole);
        await using (var admin = NpgsqlDataSource.Create(LedgerDatabase.Connection("postgres", "lab", "lab")))
        await using (var create = admin.CreateCommand($"CREATE ROLE \"{ownerRole}\" LOGIN CREATEROLE PASSWORD 'owner-password'"))
        {
            await create.ExecuteNonQueryAsync();
        }

        await db.CreateDatabaseAsync(name);
        await using (var admin = NpgsqlDataSource.Create(LedgerDatabase.Connection("postgres", "lab", "lab")))
        await using (var hand = admin.CreateCommand($"ALTER DATABASE \"{name}\" OWNER TO \"{ownerRole}\""))
        {
            await hand.ExecuteNonQueryAsync();
        }

        var ownerConnection = LedgerDatabase.Connection(name, ownerRole, "owner-password");
        await using var owner = NpgsqlDataSource.Create(ownerConnection);
        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "o-password"), default)).Violations.ShouldBeEmpty();
        await using var app = NpgsqlDataSource.Create(LedgerDatabase.Connection(name, role, "o-password"));
        var (posted, queuedByOwner) = (NewTenant(), NewTenant());
        (await new PostgresJournalStore(app).PostAsync(Fund("by-app", posted, Guid.NewGuid(), 30_00), default)).Value.ShouldBe(PostOutcome.Posted);
        (await new PostgresOpsStore(owner).TryInsertAsync(OpsItem.Open(queuedByOwner, BookIntegrityKinds.BalanceDrift, "s", "d", Now), default)).ShouldBeTrue();
        (await CountAsync(owner, "SELECT COUNT(*) FROM ledger_tenants WHERE tenant_id = @t", ("t", queuedByOwner))).ShouldBe(0);
        (await CountAsync(owner, "SELECT COUNT(*) FROM ledger_journals")).ShouldBe(0);

        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "o-password"), default)).Violations.ShouldBeEmpty();

        (await CountAsync(owner, "SELECT COUNT(*) FROM ledger_tenants WHERE tenant_id IN (@a, @b)", ("a", posted), ("b", queuedByOwner))).ShouldBe(2);
        (await CountAsync(owner, "SELECT COUNT(*) FROM pg_class WHERE relname = ANY (@t) AND relrowsecurity AND relforcerowsecurity", ("t", Book))).ShouldBe(4);
        await using (var connection = await app.OpenConnectionAsync())
        {
            (await LedgerPrivileges.ViolationsAsync(connection, null, role, default)).ShouldBeEmpty();
        }

        foreach (var args in new[] { new[] { "repair-balances" }, ["accept-journal", posted, "by-app", "reason"], ["correct-journal", posted, "by-app", AccountCode.Wallet(posted, Guid.NewGuid(), "GBP"), "reason"] })
        {
            var output = new StringWriter();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Postgres:MigrationConnectionString"] = ownerConnection }).Build();
            (await LedgerRepairCommand.RunAsync(args, configuration, output, default)).ShouldBe(1, args[0]);
            output.ToString().ShouldContain($"refused: the owner {ownerRole} is neither a superuser nor BYPASSRLS", Case.Sensitive, args[0]);
        }

        (await LedgerRepairCommand.BlindToOtherTenantsAsync(db.Owner, default)).ShouldBeNull();
    }

    [RequiresLedgerPostgresTheory]
    [MemberData(nameof(WeakenedRowSecurity))]
    public async Task The_service_refuses_a_book_whose_row_level_security_was_weakened_and_the_migration_restores_only_its_own_policy(
        string weaken, string violation, bool migrationRestores)
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var name = $"{db.Name}_w{suffix}";
        var role = $"{db.AppRole}_w{suffix}";
        await db.CreateDatabaseAsync(name);
        db.Track(role);
        await using var owner = NpgsqlDataSource.Create(LedgerDatabase.Connection(name, "lab", "lab"));
        (await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "w-password"), default)).Violations.ShouldBeEmpty();
        await using (var command = owner.CreateCommand(weaken))
        {
            await command.ExecuteNonQueryAsync();
        }

        await using (var connection = await owner.OpenConnectionAsync())
        {
            (await LedgerPrivileges.ViolationsAsync(connection, null, role, default)).ShouldContain(v => v.Contains(violation, StringComparison.Ordinal));
        }

        var again = await LedgerMigration.ApplyAsync(owner, new LedgerAppRole(role, "w-password"), default);
        again.Succeeded.ShouldBe(migrationRestores);
        if (!migrationRestores)
        {
            again.Violations.ShouldContain(v => v.Contains(violation, StringComparison.Ordinal));
        }
    }
}
