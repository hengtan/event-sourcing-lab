using Lab.Application;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Tenancy;
using Lab.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public sealed class CellPlacementTests
{
    private const string Pg = "Host=localhost;Username=lab;Password=lab;Database=";

    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => (string?)g.Last().Value)).Build();

    private static (string, string)[] TwoCells(params (string, string)[] more) =>
    [
        ("Postgres:ConnectionString", Pg + "control"),
        ("Ledger:Cells:shared:ConnectionString", Pg + "cell_shared"),
        ("Ledger:Cells:whale-1:ConnectionString", Pg + "cell_whale"),
        ("Tenants:uk:Settings:Currency", "GBP"),
        ("Tenants:whale:Settings:Currency", "GBP"),
        ("Tenants:whale:Settings:Cell", "whale-1"),
        .. more,
    ];

    private static LedgerCellTopology? Read(IConfiguration configuration) => LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration));

    [Fact]
    public void Without_cells_and_without_placements_the_ledger_keeps_one_store()
    {
        Read(Config(("Tenants:uk:Settings:Currency", "GBP"))).ShouldBeNull();
    }

    [Fact]
    public void Every_tenant_without_a_cell_is_in_the_shared_cell()
    {
        var topology = Read(Config(TwoCells()))!;

        topology.HomeOf("uk").ShouldBe("shared");
        topology.HomeOf(TenantCatalog.DefaultTenant).ShouldBe("shared");
        topology.HomeOf("whale").ShouldBe("whale-1");
        topology.HomeOf("mars").ShouldBeNull();
    }

    public static TheoryData<string, (string, string)[]> Misconfigurations => new()
    {
        {
            "Tenant 'whale' is placed in cell 'whale-1', but Ledger:Cells defines no cell",
            [("Tenants:whale:Settings:Cell", "whale-1"), ("Postgres:ConnectionString", Pg + "control")]
        },
        { "Tenant 'whale' is placed in cell 'whale-2', which Ledger:Cells does not define", TwoCells(("Tenants:whale:Settings:Cell", "whale-2")) },
        { "Ledger:Cells:whale-1:ConnectionString is required", TwoCells(("Ledger:Cells:whale-1:ConnectionString", "")) },
        { "Ledger:Cells:Bad_Name is not a valid cell name", TwoCells(("Ledger:Cells:Bad_Name:ConnectionString", Pg + "x")) },
        { "Ledger:Cells needs Postgres:ConnectionString", TwoCells(("Postgres:ConnectionString", "")) },
        { "point at the same database and schema", TwoCells(("Ledger:Cells:whale-1:ConnectionString", Pg + "cell_shared")) },
        { "MaxConcurrentWrites must be at least 1", TwoCells(("Ledger:Cells:whale-1:MaxConcurrentWrites", "0")) },
    };

    [Theory]
    [MemberData(nameof(Misconfigurations))]
    public void A_misconfigured_cell_stops_the_service_from_starting(string message, (string, string)[] settings)
    {
        var configuration = Config(settings);

        Should.Throw<InvalidOperationException>(() => Read(configuration)).Message.ShouldContain(message);
        Should.Throw<InvalidOperationException>(() => new ServiceCollection().AddLedgerInfrastructure(configuration)).Message.ShouldContain(message);
    }

    [Fact]
    public void Two_cells_in_one_database_are_isolated_by_schema()
    {
        var topology = Read(Config(TwoCells(
            ("Ledger:Cells:whale-1:ConnectionString", Pg + "cell_shared"), ("Ledger:Cells:whale-1:Schema", "whale_1"))))!;

        topology.Cells["whale-1"].EffectiveConnectionString.ShouldContain("Search Path=whale_1");
    }

    [Fact]
    public void A_recorded_placement_in_a_cell_that_was_removed_is_refused()
    {
        var topology = Read(Config(TwoCells()))!;

        Should.Throw<InvalidOperationException>(() => topology.Validate([new TenantPlacement("whale", "whale-9", PlacementState.Active, null)]))
            .Message.ShouldContain("cell 'whale-9', which Ledger:Cells does not define");
        Should.Throw<InvalidOperationException>(() => topology.Validate([new TenantPlacement("whale", "shared", PlacementState.Migrating, "gone")]))
            .Message.ShouldContain("moving tenant 'whale' to cell 'gone'");
        Should.NotThrow(() => topology.Validate([new TenantPlacement("whale", "shared", PlacementState.Active, null)]));
    }

    private sealed class Cells
    {
        public InMemoryJournalStore Shared { get; } = new();

        public InMemoryJournalStore Whale { get; } = new();

        public FakeDirectory Directory { get; } = new();

        public CellRoutedJournalStore Router { get; }

        public Cells(int whaleSlots = 8)
        {
            var configuration = Config(TwoCells(("Ledger:Placement:CacheSeconds", "0")));
            var topology = LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration))!;
            Router = new CellRoutedJournalStore(
                new TenantPlacements(Directory, topology, TimeProvider.System),
                new Dictionary<string, IJournalStore> { ["shared"] = Shared, ["whale-1"] = Whale },
                new Dictionary<string, int> { ["shared"] = 8, ["whale-1"] = whaleSlots });
        }
    }

    private sealed class FakeDirectory : ITenantPlacementDirectory
    {
        public Dictionary<string, TenantPlacement> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<TenantPlacement?> FindAsync(string tenant, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(tenant));

        public Task<IReadOnlyList<TenantPlacement>> AllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TenantPlacement>>([.. Rows.Values]);

        public Task<bool> BeginMoveAsync(string tenant, string from, string to, CancellationToken ct)
        {
            Rows[tenant] = new TenantPlacement(tenant, from, PlacementState.Migrating, to);
            return Task.FromResult(true);
        }

        public Task<bool> CompleteMoveAsync(string tenant, string from, string to, CancellationToken ct)
        {
            Rows[tenant] = new TenantPlacement(tenant, to, PlacementState.Active, null);
            return Task.FromResult(true);
        }

        public Task AbortMoveAsync(string tenant, string from, CancellationToken ct)
        {
            Rows[tenant] = new TenantPlacement(tenant, from, PlacementState.Active, null);
            return Task.CompletedTask;
        }
    }

    private static Journal Fund(string tenant, Guid customer, long amount) =>
        Books.FundWallet(Guid.NewGuid().ToString(), tenant, customer, "GBP", amount, DateTimeOffset.UtcNow).Value;

    [Fact]
    public async Task Each_tenant_reads_and_writes_only_the_store_of_its_cell()
    {
        var cells = new Cells();
        var (ukCustomer, whaleCustomer) = (Guid.NewGuid(), Guid.NewGuid());

        (await cells.Router.PostAsync(Fund("uk", ukCustomer, 10_00), default)).IsSuccess.ShouldBeTrue();
        (await cells.Router.PostAsync(Fund("whale", whaleCustomer, 99_00), default)).IsSuccess.ShouldBeTrue();

        (await cells.Shared.BalancesAsync("whale", default)).ShouldBeEmpty();
        (await cells.Whale.BalancesAsync("uk", default)).ShouldBeEmpty();
        (await cells.Shared.BalanceAsync(AccountCode.Wallet("uk", ukCustomer, "GBP"), default)).ShouldBe(10_00);
        (await cells.Whale.BalanceAsync(AccountCode.Wallet("whale", whaleCustomer, "GBP"), default)).ShouldBe(99_00);
        (await cells.Router.BalanceAsync(AccountCode.Wallet("whale", whaleCustomer, "GBP"), default)).ShouldBe(99_00);
        (await cells.Router.BalancesAsync("uk", default)).Keys.ShouldAllBe(account => account.StartsWith("uk:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_migrating_tenant_is_refused_for_writes_but_still_reads_from_the_cell_it_is_leaving()
    {
        var cells = new Cells();
        var customer = Guid.NewGuid();
        await cells.Router.PostAsync(Fund("uk", customer, 10_00), default);
        await cells.Directory.BeginMoveAsync("uk", "shared", "whale-1", default);

        var refused = await cells.Router.PostAsync(Fund("uk", customer, 5_00), default);

        refused.Error.Code.ShouldBe(CellErrors.MigratingCode);
        refused.Error.Type.ShouldBe(Lab.SharedKernel.ErrorType.Unavailable);
        (await cells.Router.BalanceAsync(AccountCode.Wallet("uk", customer, "GBP"), default)).ShouldBe(10_00);
        (await cells.Router.PostAsync(Fund("whale", Guid.NewGuid(), 1_00), default)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task An_unknown_tenant_has_no_cell_and_is_refused()
    {
        var cells = new Cells();

        (await cells.Router.PostAsync(Fund("mars", Guid.NewGuid(), 1_00), default)).Error.ShouldBe(CellErrors.NoPlacement);
        await Should.ThrowAsync<InvalidOperationException>(() => cells.Router.BalancesAsync("mars", default));
    }

    [Fact]
    public async Task Journal_calls_are_measured_with_the_cell_as_a_tag()
    {
        using var metrics = new MetricRecorder();
        var cells = new Cells();
        var customer = Guid.NewGuid();
        var journal = Fund("whale", customer, 3_00);

        await cells.Router.PostAsync(journal, default);
        await cells.Router.PostAsync(journal, default);
        await cells.Router.PostAsync(Fund("uk", Guid.NewGuid(), 1_00), default);

        var whale = metrics.Of("lab.ledger.journal.duration", "cell", "whale-1");
        whale.Count(s => Equals(s.Tags["outcome"], "posted") && Equals(s.Tags["operation"], "post")).ShouldBeGreaterThanOrEqualTo(1);
        whale.Count(s => Equals(s.Tags["outcome"], "duplicate")).ShouldBeGreaterThanOrEqualTo(1);
        metrics.Of("lab.ledger.journal.duration", "cell", "shared").ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_harness_running_on_cells_keeps_every_money_rule()
    {
        var cells = new Cells();
        var harness = new Harness(cells.Router);
        var customer = Guid.NewGuid();

        await harness.Fund(customer, 100_00);
        var deposit = await harness.Send<OpenDepositCommand, Guid>(new("uk", customer, "GBP", 40_00, 30, 100, "acme", Guid.NewGuid().ToString()));

        deposit.IsSuccess.ShouldBeTrue();
        (await cells.Shared.BalanceAsync(AccountCode.TermDeposit("uk", customer, "GBP"), default)).ShouldBe(40_00);
        (await cells.Whale.BalancesAsync("uk", default)).ShouldBeEmpty();
        (await harness.Sp.GetRequiredService<ILedgerQueries>().TrialBalanceAsync("uk", default)).Balanced.ShouldBeTrue();
    }
}
