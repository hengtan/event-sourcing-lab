using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit.Abstractions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Cells against a real Postgres: each cell is its own database. A tenant writes only to its cell, a locked cell does not hold up the
/// others, no tenant reads another cell, and a tenant moves between cells only when both sides add up to the same money.
/// </summary>
public sealed class LedgerCellTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private readonly List<NpgsqlDataSource> _sources = [];

    private string Database(string name) => $"lcell_{name}_{_suffix}";

    private string Connection(string name) => new NpgsqlConnectionStringBuilder(Admin) { Database = Database(name) }.ConnectionString;

    public async Task InitializeAsync()
    {
        if (!RequiresInfraFactAttribute.IsReachable(5432))
        {
            return;
        }

        await using var admin = NpgsqlDataSource.Create(Admin);
        foreach (var name in new[] { "control", "shared", "whale" })
        {
            await using var create = admin.CreateCommand($"CREATE DATABASE \"{Database(name)}\"");
            await create.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var factory in _factories)
        {
            await factory.DisposeAsync();
        }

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
        foreach (var name in new[] { "control", "shared", "whale" })
        {
            await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{Database(name)}\" WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private Dictionary<string, string?> Configuration(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Auth:SigningKey"] = Settings.SigningKey,
            ["Postgres:ConnectionString"] = Connection("control"),
            ["Ledger:Cells:shared:ConnectionString"] = Connection("shared"),
            ["Ledger:Cells:whale-1:ConnectionString"] = Connection("whale"),
            ["Ledger:Placement:CacheSeconds"] = "0",
            ["Tenants:uk:Settings:Currency"] = "GBP",
            ["Tenants:uk:Settings:AllowedCurrencies:0"] = "GBP",
            ["Tenants:whale:Settings:Currency"] = "GBP",
            ["Tenants:whale:Settings:Cell"] = "whale-1",
            ["Tenants:grow:Settings:Currency"] = "GBP",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    private HttpClient Ledger(params (string Key, string Value)[] extra)
    {
        var settings = Configuration(extra);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });
        _factories.Add(factory);
        return factory.CreateClient();
    }

    private NpgsqlDataSource Source(string name)
    {
        var source = NpgsqlDataSource.Create(Connection(name));
        _sources.Add(source);
        return source;
    }

    private PostgresJournalStore Store(string name) => new(Source(name));

    private static string Token(string subject, string role, string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Req(HttpMethod method, string url, string token, object? body = null, string? key = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return request;
    }

    private static Task<HttpResponseMessage> Fund(HttpClient client, string tenant, Guid customer, long amount, string? key = null) =>
        client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service, tenant), new FundWalletRequest(customer, "GBP", amount), key));

    private static async Task<long> Wallet(HttpClient client, string tenant, Guid customer)
    {
        var response = await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", Token("bank", LabRoles.Service, tenant)));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<WalletResponse>())!.BalanceMinor;
    }

    private static async Task<string?> Title(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    private async Task<long> Rows(string database, string tenant)
    {
        await using var command = Source(database).CreateCommand("SELECT COUNT(*) FROM ledger_journals WHERE tenant_id = @t");
        command.Parameters.AddWithValue("t", tenant);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(int Code, string Output)> Cells(params string[] args)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Configuration()).Build();
        var writer = new StringWriter();
        var code = await LedgerCellsCommand.RunAsync(args, configuration, writer, default);
        output.WriteLine($"$ cells {string.Join(' ', args)}  (exit {code})");
        output.WriteLine(writer.ToString());
        return (code, writer.ToString());
    }

    private async Task<NpgsqlTransaction> LockAsync(string database)
    {
        var connection = await Source(database).OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("LOCK TABLE ledger_journals IN ACCESS EXCLUSIVE MODE", connection, transaction);
        await command.ExecuteNonQueryAsync();
        return transaction;
    }

    [RequiresInfraFact(5432)]
    public async Task Tenants_in_different_cells_write_to_different_databases()
    {
        using var client = Ledger();
        var (uk, whale) = (Guid.NewGuid(), Guid.NewGuid());

        (await Fund(client, "uk", uk, 10_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Fund(client, "whale", whale, 70_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        (await Rows("shared", "uk")).ShouldBe(1);
        (await Rows("shared", "whale")).ShouldBe(0);
        (await Rows("whale", "whale")).ShouldBe(1);
        (await Rows("whale", "uk")).ShouldBe(0);
        (await Wallet(client, "uk", uk)).ShouldBe(10_00);
        (await Wallet(client, "whale", whale)).ShouldBe(70_00);
    }

    [RequiresInfraFact(5432)]
    public async Task No_tenant_reads_the_journals_of_another_cell()
    {
        using var client = Ledger();
        var whale = Guid.NewGuid();
        (await Fund(client, "whale", whale, 70_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        (await Wallet(client, "uk", whale)).ShouldBe(0);
        var statement = await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{whale}/GBP/statement", Token("bank", LabRoles.Service, "uk")));
        (await statement.Content.ReadFromJsonAsync<JournalsResponse>())!.Journals.ShouldBeEmpty();
        var trial = await client.SendAsync(Req(HttpMethod.Get, "/ledger/trial-balance", Token("ops", LabRoles.Operator, "uk")));
        (await trial.Content.ReadFromJsonAsync<TrialBalanceResponse>())!.Balances.Keys.ShouldAllBe(account => account.StartsWith("uk:", StringComparison.Ordinal));
        (await Store("shared").BalanceAsync(AccountCode.Wallet("whale", whale, "GBP"), default)).ShouldBe(0);
        (await Store("whale").BalanceAsync(AccountCode.Wallet("whale", whale, "GBP"), default)).ShouldBe(70_00);
    }

    [RequiresInfraFact(5432)]
    public async Task A_locked_whale_cell_does_not_block_the_writes_of_the_shared_cell()
    {
        using var metrics = new MetricRecorder();
        using var client = Ledger(("Capacity:WriteConcurrency", "6"), ("Capacity:QueueWaitMs", "2000"), ("Ledger:Cells:whale-1:MaxConcurrentWrites", "2"));
        (await Fund(client, "whale", Guid.NewGuid(), 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Fund(client, "uk", Guid.NewGuid(), 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var whale = Guid.NewGuid();

        var transaction = await LockAsync("whale");
        var stuck = Enumerable.Range(0, 10).Select(_ => Fund(client, "whale", whale, 1_00)).ToList();
        await Task.Delay(500);

        var clock = Stopwatch.StartNew();
        var slowest = TimeSpan.Zero;
        for (var i = 0; i < 20; i++)
        {
            var started = clock.Elapsed;
            (await Fund(client, "uk", Guid.NewGuid(), 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
            slowest = TimeSpan.FromTicks(Math.Max(slowest.Ticks, (clock.Elapsed - started).Ticks));
        }

        output.WriteLine($"20 uk writes while whale-1 was locked: {clock.ElapsedMilliseconds} ms in total, slowest {slowest.TotalMilliseconds:F0} ms");
        slowest.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        var refusedFast = stuck.Where(t => t.IsCompleted).ToList();
        refusedFast.Count.ShouldBe(8);
        foreach (var response in refusedFast.Select(t => t.Result))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            (await Title(response)).ShouldBe(CellErrors.SaturatedCode);
            response.Headers.RetryAfter.ShouldNotBeNull();
        }

        await transaction.CommitAsync();
        await transaction.Connection!.DisposeAsync();
        var released = await Task.WhenAll(stuck);
        released.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(2);
        (await Wallet(client, "whale", whale)).ShouldBe(2_00);
        metrics.Of("lab.ledger.journal.errors", "cell", "whale-1").Count(s => Equals(s.Tags["reason"], "saturated")).ShouldBe(8);
        metrics.Of("lab.ledger.journal.errors", "cell", "shared").ShouldBeEmpty();
        metrics.Of("lab.ledger.journal.duration", "cell", "shared").Count(s => Equals(s.Tags["outcome"], "posted")).ShouldBeGreaterThanOrEqualTo(21);
    }

    [RequiresInfraFact(5432)]
    public async Task Without_its_own_bulkhead_a_locked_cell_would_fill_the_write_capacity_every_tenant_shares()
    {
        using var client = Ledger(("Capacity:WriteConcurrency", "6"), ("Capacity:QueueWaitMs", "100"), ("Ledger:Cells:whale-1:MaxConcurrentWrites", "64"));
        (await Fund(client, "whale", Guid.NewGuid(), 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var transaction = await LockAsync("whale");
        var stuck = Enumerable.Range(0, 6).Select(_ => Fund(client, "whale", Guid.NewGuid(), 1_00)).ToList();
        await Task.Delay(500);

        var neighbour = await Fund(client, "uk", Guid.NewGuid(), 1_00);

        neighbour.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await Title(neighbour)).ShouldBe("service_saturated");
        await transaction.CommitAsync();
        await transaction.Connection!.DisposeAsync();
        (await Task.WhenAll(stuck)).ShouldAllBe(r => r.StatusCode == HttpStatusCode.Created);
    }

    [RequiresInfraFact(5432)]
    public async Task A_slow_cell_fails_its_own_writes_and_counts_the_errors_under_its_name()
    {
        using var metrics = new MetricRecorder();
        using var client = Ledger(("Ledger:Cells:whale-1:ConnectionString", Connection("whale") + ";Command Timeout=1"));
        (await Fund(client, "whale", Guid.NewGuid(), 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var transaction = await LockAsync("whale");
        var failed = await Fund(client, "whale", Guid.NewGuid(), 1_00);
        var neighbour = await Fund(client, "uk", Guid.NewGuid(), 1_00);
        await transaction.CommitAsync();
        await transaction.Connection!.DisposeAsync();

        failed.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        neighbour.StatusCode.ShouldBe(HttpStatusCode.Created);
        metrics.Of("lab.ledger.journal.errors", "cell", "whale-1").ShouldContain(s => Equals(s.Tags["reason"], "timeout") && Equals(s.Tags["operation"], "post"));
        metrics.Of("lab.ledger.journal.errors", "cell", "shared").ShouldBeEmpty();
    }

    [RequiresInfraFact(5432)]
    public async Task A_write_while_the_tenant_is_migrating_is_refused_with_503_and_Retry_After_and_reads_go_on()
    {
        using var client = Ledger();
        var customer = Guid.NewGuid();
        (await Fund(client, "grow", customer, 30_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var directory = new PostgresTenantPlacementDirectory(Source("control"));

        (await directory.BeginMoveAsync("grow", "shared", "whale-1", default)).ShouldBeTrue();
        var refused = await Fund(client, "grow", customer, 5_00);

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await Title(refused)).ShouldBe(CellErrors.MigratingCode);
        refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(2));
        (await Wallet(client, "grow", customer)).ShouldBe(30_00);
        (await Fund(client, "uk", Guid.NewGuid(), 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        await directory.AbortMoveAsync("grow", "shared", default);
        (await Fund(client, "grow", customer, 5_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Wallet(client, "grow", customer)).ShouldBe(35_00);
    }

    [RequiresInfraFact(5432)]
    public async Task The_fence_in_the_store_refuses_a_write_even_when_the_router_still_thinks_the_tenant_is_active()
    {
        using var client = Ledger();
        var customer = Guid.NewGuid();
        (await Fund(client, "grow", customer, 30_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        await Store("shared").FreezeAsync("grow", FenceState.Frozen, null, default);
        var refused = await Fund(client, "grow", customer, 5_00);

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await Title(refused)).ShouldBe(CellErrors.MigratingCode);
        refused.Headers.RetryAfter.ShouldNotBeNull();
        (await Rows("shared", "grow")).ShouldBe(1);
        await Store("shared").UnfreezeAsync("grow", default);
        (await Fund(client, "grow", customer, 5_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [RequiresInfraFact(5432)]
    public async Task Moving_a_tenant_copies_every_journal_and_both_cells_add_up_to_the_same_money()
    {
        using var client = Ledger();
        var customers = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < customers.Count; i++)
        {
            (await Fund(client, "grow", customers[i], (i + 1) * 10_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var deposit = await client.SendAsync(Req(HttpMethod.Post, "/deposits", Token(customers[0].ToString(), LabRoles.Customer, "grow"),
            new OpenDepositRequest(customers[0], "GBP", 4_00, 30, 100, "acme")));
        deposit.StatusCode.ShouldBe(HttpStatusCode.Created);
        var before = await Store("shared").ChecksumAsync("grow", default);

        var (code, text) = await Cells("move", "grow", "whale-1");

        code.ShouldBe(0);
        text.ShouldContain("checksums match");
        text.ShouldContain("outcome: moved");
        var source = await Store("shared").ChecksumAsync("grow", default);
        var target = await Store("whale").ChecksumAsync("grow", default);
        target.Digest.ShouldBe(before.Digest);
        source.Digest.ShouldBe(before.Digest);
        target.Journals.ShouldBe(before.Journals);
        target.Journals.ShouldBeGreaterThan(5);
        target.TrialBalanceIsZero.ShouldBeTrue();
        target.BalancesMatchLines.ShouldBeTrue();
        (await Store("shared").FenceOfAsync("grow", default)).ShouldBe(new TenantFence(FenceState.Moved, "whale-1"));
        (await new PostgresTenantPlacementDirectory(Source("control")).FindAsync("grow", default))
            .ShouldBe(new TenantPlacement("grow", "whale-1", PlacementState.Active, null));

        for (var i = 0; i < customers.Count; i++)
        {
            (await Wallet(client, "grow", customers[i])).ShouldBe((i + 1) * 10_00 - (i == 0 ? 4_00 - 4 : 0));
        }

        (await Fund(client, "grow", customers[1], 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Rows("whale", "grow")).ShouldBe(before.Journals + 1);
        (await Rows("shared", "grow")).ShouldBe(before.Journals);
        (await Store("shared").PostAsync(Books.FundWallet("late", "grow", customers[1], "GBP", 1_00, DateTimeOffset.UtcNow).Value, default))
            .Error.ShouldBe(CellErrors.TenantMoved);

        var again = await Cells("move", "grow", "whale-1");
        again.Code.ShouldBe(0);
        again.Output.ShouldContain("already in whale-1");
        (await Cells("list")).Output.ShouldContain("grow\twhale-1\tactive");
    }

    [RequiresInfraFact(5432)]
    public async Task Writes_racing_a_migration_are_either_booked_once_in_the_new_cell_or_refused_with_503()
    {
        using var client = Ledger();
        var writers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        foreach (var customer in writers)
        {
            (await Fund(client, "grow", customer, 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var booked = writers.ToDictionary(c => c, _ => 1_00L);
        var statuses = new System.Collections.Concurrent.ConcurrentBag<HttpStatusCode>();
        using var stop = new CancellationTokenSource();
        var loops = writers.Select(customer => Task.Run(async () =>
        {
            var amount = 1L;
            while (!stop.IsCancellationRequested)
            {
                var response = await Fund(client, "grow", customer, amount);
                statuses.Add(response.StatusCode);
                if (response.StatusCode == HttpStatusCode.Created)
                {
                    lock (booked)
                    {
                        booked[customer] += amount;
                    }
                }

                amount++;
            }
        })).ToList();

        await Task.Delay(300);
        var (code, _) = await Cells("move", "grow", "whale-1");
        await Task.Delay(300);
        await stop.CancelAsync();
        await Task.WhenAll(loops);

        code.ShouldBe(0);
        output.WriteLine($"writes during the move: {statuses.Count(s => s == HttpStatusCode.Created)} booked, {statuses.Count(s => s == HttpStatusCode.ServiceUnavailable)} refused with 503");
        statuses.ShouldAllBe(s => s == HttpStatusCode.Created || s == HttpStatusCode.ServiceUnavailable);
        var whale = Store("whale");
        foreach (var customer in writers)
        {
            (await whale.BalanceAsync(AccountCode.Wallet("grow", customer, "GBP"), default)).ShouldBe(booked[customer]);
            (await Wallet(client, "grow", customer)).ShouldBe(booked[customer]);
        }

        (await whale.ChecksumAsync("grow", default)).TrialBalanceIsZero.ShouldBeTrue();
    }

    [RequiresInfraFact(5432)]
    public async Task A_move_that_does_not_add_up_is_aborted_and_the_tenant_stays_where_it_was()
    {
        using var client = Ledger();
        var customer = Guid.NewGuid();
        (await Fund(client, "grow", customer, 50_00, key: "first")).StatusCode.ShouldBe(HttpStatusCode.Created);
        await PostgresJournalStore.EnsureAsync(Source("whale"), default);
        (await Store("whale").PostAsync(Books.FundWallet("fund:grow:first", "grow", Guid.NewGuid(), "GBP", 1, DateTimeOffset.UtcNow).Value, default)).IsSuccess.ShouldBeTrue();
        var before = await Store("shared").ChecksumAsync("grow", default);

        var (code, text) = await Cells("move", "grow", "whale-1");

        code.ShouldBe(2);
        text.ShouldContain("outcome: aborted");
        text.ShouldContain("grow stays in shared");
        (await Store("shared").ChecksumAsync("grow", default)).Digest.ShouldBe(before.Digest);
        (await Store("shared").FenceOfAsync("grow", default)).ShouldBeNull();
        (await new PostgresTenantPlacementDirectory(Source("control")).FindAsync("grow", default))
            .ShouldBe(new TenantPlacement("grow", "shared", PlacementState.Active, null));
        (await Fund(client, "grow", customer, 1_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Rows("shared", "grow")).ShouldBe(2);
        (await Wallet(client, "grow", customer)).ShouldBe(51_00);
    }

    [RequiresInfraFact(5432)]
    public async Task A_move_interrupted_after_a_partial_copy_resumes_and_copies_only_what_is_missing()
    {
        using var client = Ledger();
        for (var i = 0; i < 6; i++)
        {
            (await Fund(client, "grow", Guid.NewGuid(), 10_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var directory = new PostgresTenantPlacementDirectory(Source("control"));
        var shared = Store("shared");
        await PostgresJournalStore.EnsureAsync(Source("whale"), default);
        (await directory.BeginMoveAsync("grow", "shared", "whale-1", default)).ShouldBeTrue();
        await shared.FreezeAsync("grow", FenceState.Frozen, null, default);
        var journals = await shared.ExportAsync("grow", default);
        (await Store("whale").ImportAsync("grow", [.. journals.Take(4)], default)).Value.ShouldBe(4);

        var (code, text) = await Cells("move", "grow", "whale-1");

        code.ShouldBe(0);
        text.ShouldContain("resuming the move");
        text.ShouldContain("copied 2 of 6 journals into whale-1 (4 were already there)");
        (await Store("whale").ChecksumAsync("grow", default)).Digest.ShouldBe((await shared.ChecksumAsync("grow", default)).Digest);
        (await Cells("move", "grow", "whale-1")).Output.ShouldContain("already in whale-1");
    }

    [RequiresInfraFact(5432)]
    public async Task A_recorded_placement_in_a_cell_that_is_no_longer_configured_stops_the_ledger_from_starting()
    {
        var control = Source("control");
        await PostgresTenantPlacementDirectory.EnsureAsync(control, default);
        await using (var insert = control.CreateCommand("INSERT INTO ledger_placements (tenant_id, cell, state) VALUES ('grow', 'whale-9', 'active')"))
        {
            await insert.ExecuteNonQueryAsync();
        }

        Should.Throw<InvalidOperationException>(() => Ledger()).Message.ShouldContain("tenant 'grow' in cell 'whale-9', which Ledger:Cells does not define");
    }

    [RequiresInfraFact(5432)]
    public async Task Two_cells_can_be_two_schemas_of_one_database_and_each_keeps_its_own_append_only_book()
    {
        using var client = Ledger(
            ("Ledger:Cells:shared:ConnectionString", Connection("shared")), ("Ledger:Cells:shared:Schema", "cell_shared"),
            ("Ledger:Cells:whale-1:ConnectionString", Connection("shared")), ("Ledger:Cells:whale-1:Schema", "cell_whale"));

        (await Fund(client, "uk", Guid.NewGuid(), 10_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Fund(client, "whale", Guid.NewGuid(), 20_00)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var source = Source("shared");
        foreach (var (schema, tenant, other) in new[] { ("cell_shared", "uk", "whale"), ("cell_whale", "whale", "uk") })
        {
            await using var count = source.CreateCommand($"SELECT COUNT(*) FILTER (WHERE tenant_id = '{tenant}'), COUNT(*) FILTER (WHERE tenant_id = '{other}') FROM {schema}.ledger_journals");
            await using var reader = await count.ExecuteReaderAsync();
            await reader.ReadAsync();
            reader.GetInt64(0).ShouldBe(1);
            reader.GetInt64(1).ShouldBe(0);
        }

        await using var tamper = source.CreateCommand("UPDATE cell_whale.ledger_postings SET amount = amount + 1");
        (await Should.ThrowAsync<PostgresException>(() => tamper.ExecuteNonQueryAsync())).MessageText.ShouldContain("append-only");
    }
}
