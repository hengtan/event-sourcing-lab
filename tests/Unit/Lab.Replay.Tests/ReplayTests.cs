using System.Text.Json.Nodes;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Projections;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Replay.Tests;

/// <summary>
/// Replays the recorded corpus through every projector, the aggregate folds and the upcaster chain, as the services wire them, and compares
/// each result with its approved golden file. Nothing here needs infrastructure: the stores are the in-memory ones the projections already
/// support, and the serializer is the one the service registers.
/// </summary>
public sealed class ReplayTests
{
    private static readonly IReadOnlyList<CorpusEvent> AccountEvents = Corpus.Events(Corpus.Accounts);
    private static readonly IReadOnlyList<CorpusEvent> LedgerEvents = Corpus.Events(Corpus.Ledger);

    private static ServiceProvider AccountsService()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddInMemoryEventStore().AddInMemoryIdempotency().AddAccountsApplication();
        services.AddInMemoryReadModel<AccountReadModel>().AddInMemoryReadModel<MonthlySpending>().AddInMemoryReadModel<HolderAccount>()
            .AddInMemoryReadModel<JournalEntry>().AddInMemoryReadModel<ShardTotal>();
        services.AddSingleton<IStatementSearchLanguage>(new DemoCatalogLanguage());
        return services.BuildServiceProvider();
    }

    private static List<SubscribedEvent> Read(IServiceProvider sp, IEnumerable<CorpusEvent> events, string category)
    {
        var serializer = sp.GetRequiredService<EventSerializer>();
        var all = events.ToList();
        var heads = Corpus.Heads(all);
        return [.. all.Where(e => e.IsIn(category)).Select(e => e.Read(serializer, heads.GetValueOrDefault(e.Stream)))];
    }

    private static async Task<ServiceProvider> ProjectedAsync()
    {
        var sp = AccountsService();
        foreach (var registration in sp.GetServices<ProjectionRegistration>())
        {
            foreach (var e in Read(sp, AccountEvents, registration.Category))
            {
                await registration.Projection.ApplyAsync(e, default);
            }
        }

        return sp;
    }

    private static async Task<IReadOnlyList<T>> All<T>(IServiceProvider sp, Func<T, string> id) where T : class =>
        [.. (await sp.GetRequiredService<IReadModelStore<T>>().ListAsync(string.Empty, default)).OrderBy(id, StringComparer.Ordinal)];

    [Fact]
    public async Task Every_accounts_projection_is_replayed_by_this_suite()
    {
        await using var sp = AccountsService();

        sp.GetServices<ProjectionRegistration>().Select(r => r.Projection.Name).Order(StringComparer.Ordinal).ShouldBe(
        [
            AccountReadModelProjection.ProjectionName, MonthlySpendingProjection.ProjectionName, HolderAccountsProjection.ProjectionName,
            HotShardProjection.ProjectionName, JournalProjection.ProjectionName, TenantEventFeedProjection.ProjectionName,
            StatementSearchProjection.ProjectionName, AccountAnalyticsProjection.ProjectionName, ShardAnalyticsProjection.ProjectionName,
        ], ignoreOrder: true);
    }

    [Fact]
    public async Task Account_read_model_matches_the_golden()
    {
        await using var sp = await ProjectedAsync();
        Golden.Verify("accounts-read-model", await All<AccountReadModel>(sp, m => m.Id));
    }

    [Fact]
    public async Task Monthly_spending_matches_the_golden()
    {
        await using var sp = await ProjectedAsync();
        Golden.Verify("accounts-monthly-spending", await All<MonthlySpending>(sp, m => m.Id));
    }

    [Fact]
    public async Task Accounts_by_holder_match_the_golden()
    {
        await using var sp = await ProjectedAsync();
        Golden.Verify("accounts-by-holder", await All<HolderAccount>(sp, m => m.Id));
    }

    [Fact]
    public async Task Double_entry_journal_matches_the_golden()
    {
        await using var sp = await ProjectedAsync();
        Golden.Verify("accounts-journal", await All<JournalEntry>(sp, m => m.Id));
    }

    [Fact]
    public async Task Hot_account_shard_totals_match_the_golden()
    {
        await using var sp = await ProjectedAsync();
        Golden.Verify("accounts-hot-shards", await All<ShardTotal>(sp, m => m.Id));
    }

    [Fact]
    public async Task Statement_search_rows_match_the_golden_and_follow_the_tenant_language()
    {
        await using var sp = await ProjectedAsync();
        var lines = ((InMemoryStatementSearchStore)sp.GetRequiredService<IStatementSearchStore>()).Lines();
        var statements = (await All<AccountReadModel>(sp, m => m.Id)).ToDictionary(m => Guid.Parse(m.Id));

        lines.Count.ShouldBe(statements.Values.Sum(m => m.Statement.Count(l => l.Kind != "account-opened")));
        lines.Where(l => l.TenantId == "uk").ShouldAllBe(l => l.Config == SearchConfigs.English);
        lines.Where(l => l.TenantId is "br" or "default").ShouldAllBe(l => l.Config == SearchConfigs.Portuguese);
        Golden.Verify("accounts-statement-search", lines);
    }

    [Fact]
    public async Task Tenant_analytics_match_the_golden_and_agree_with_the_journal()
    {
        await using var sp = await ProjectedAsync();
        var cells = ((InMemoryTenantAnalyticsStore)sp.GetRequiredService<ITenantAnalyticsStore>()).Cells();
        var journal = await All<JournalEntry>(sp, m => m.Id);
        var shards = await All<ShardTotal>(sp, m => m.Id);

        cells.Sum(c => c.Count).ShouldBe(journal.Count(j => j.Kind is not "sweep") + Read(sp, AccountEvents, HotShardRouter.StreamCategory).Count(e => e.Data is AccountShardCredited));
        cells.Where(c => c.Type is MovementTypes.Deposit or MovementTypes.TransferIn or MovementTypes.TransferReversal).Sum(c => c.TotalMinor).ShouldBe(
            (long)(journal.Where(j => j.Kind == "deposit").Sum(j => j.Postings.Sum(p => p.Credit)) * 100 + shards.Sum(s => s.Credited) * 100));
        cells.ShouldAllBe(c => c.Count > 0 && c.TotalMinor > 0);
        Golden.Verify("accounts-tenant-analytics", cells.Select(c => new { c.TenantId, c.Currency, c.TimeZone, Week = c.Week.ToString(), c.Type, c.Count, c.TotalMinor, c.LastAt }).ToList());
    }

    [Fact]
    public async Task Tenant_analytics_rebuilt_and_redelivered_give_the_same_rows()
    {
        await using var sp = await ProjectedAsync();
        var store = (InMemoryTenantAnalyticsStore)sp.GetRequiredService<ITenantAnalyticsStore>();
        var first = store.Cells();
        var projections = sp.GetServices<ProjectionRegistration>().Where(r => r.Projection is TenantAnalyticsProjection).ToList();

        foreach (var registration in projections)
        {
            foreach (var e in Read(sp, AccountEvents, registration.Category))
            {
                await registration.Projection.ApplyAsync(e, default);
            }
        }

        store.Cells().ShouldBe(first);

        foreach (var registration in projections)
        {
            await registration.Projection.ResetAsync(default);
            foreach (var e in Read(sp, AccountEvents, registration.Category))
            {
                await registration.Projection.ApplyAsync(e, default);
            }
        }

        store.Cells().ShouldBe(first);
    }

    private sealed class DemoCatalogLanguage : IStatementSearchLanguage
    {
        private static readonly TenantCatalog Catalog = TenantCatalog.Demo();

        public string LocaleOf(string tenantId) => Catalog.Find(tenantId)?.Locale ?? TenantCatalog.PlatformBaseline.Locale;
    }

    [Fact]
    public async Task Tenant_event_feed_matches_the_golden()
    {
        await using var sp = await ProjectedAsync();
        var feed = sp.GetRequiredService<ITenantEventFeedStore>();
        var tenants = (await All<AccountReadModel>(sp, m => m.Id)).Select(m => TenantEventFeed.Normalize(m.TenantId)).Distinct().Order(StringComparer.Ordinal);

        var byTenant = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            byTenant[tenant] = (await feed.ReadAsync(tenant, null, TenantEventFeed.MaxLimit, default))
                .Select(e => new { e.Id, e.Position, Payload = JsonNode.Parse(e.Payload) }).ToList();
        }

        Golden.Verify("accounts-tenant-feed", byTenant);
    }

    [Fact]
    public async Task Integration_envelopes_sent_to_the_broker_match_the_golden()
    {
        await using var sp = AccountsService();
        var envelopes = Read(sp, AccountEvents, Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory)
            .Select(e => (e.Position, Message: AccountIntegrationMapper.Map(e)))
            .Where(m => m.Message is not null)
            .Select(m => new { m.Position, m.Message!.Id, m.Message.Type, m.Message.Key, m.Message.CreatedAt, m.Message.CorrelationId, Payload = JsonNode.Parse(m.Message.Payload) });

        Golden.Verify("accounts-integration-envelopes", envelopes.ToList());
    }

    [Fact]
    public async Task Reconciliation_over_the_projected_journal_matches_the_golden()
    {
        await using var sp = await ProjectedAsync();
        var asOf = AccountEvents.Max(e => DateTimeOffset.Parse(e.Data["occurredAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));

        var report = Lab.Accounts.Application.Reconciler.Run(await All<JournalEntry>(sp, m => m.Id), await All<AccountReadModel>(sp, m => m.Id), asOf);

        report.Healthy.ShouldBeTrue();
        Golden.Verify("accounts-reconciliation", report);
    }

    [Fact]
    public async Task Account_and_shard_aggregates_rebuilt_from_the_streams_match_the_golden()
    {
        await using var sp = AccountsService();
        var states = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var stream in Read(sp, AccountEvents, Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory).GroupBy(e => e.Stream.Value))
        {
            var account = Account.FromHistory(stream.Select(e => e.Data));
            var state = account.CaptureSnapshot();
            states[stream.Key] = new { account.Version, State = state with { References = [.. state.References.Order(StringComparer.Ordinal)] } };
        }

        foreach (var stream in Read(sp, AccountEvents, HotShardRouter.StreamCategory).GroupBy(e => e.Stream.Value))
        {
            var shard = Rehydrate<AccountShard>(stream.Select(e => e.Data));
            var state = shard.CaptureSnapshot();
            states[stream.Key] = new { shard.Version, State = state with { Tokens = [.. state.Tokens.Order(StringComparer.Ordinal)] } };
        }

        Golden.Verify("accounts-aggregates", states);
    }

    [Fact]
    public async Task Events_stored_in_an_old_version_read_back_through_the_upcasters_as_the_golden_says()
    {
        await using var sp = AccountsService();
        var registry = sp.GetRequiredService<EventTypeRegistry>();
        var serializer = sp.GetRequiredService<EventSerializer>();
        var heads = Corpus.Heads(AccountEvents);

        var upcast = AccountEvents
            .Where(e => !registry.IsKnown(e.Type))
            .Select(e => (Stored: e, Read: e.Read(serializer, heads.GetValueOrDefault(e.Stream))))
            .Select(p => new { p.Stored.Position, p.Stored.Stream, StoredType = p.Stored.Type, ReadType = registry.NameOf(p.Read.Data.GetType()), Data = (object)p.Read.Data })
            .ToList();

        upcast.ShouldNotBeEmpty();
        Golden.Verify("accounts-upcast-events", upcast);
    }

    [Fact]
    public async Task Ledger_aggregates_rebuilt_from_the_streams_match_the_golden()
    {
        var services = new ServiceCollection().AddEventSourcing(typeof(FundHold).Assembly);
        await using var sp = services.BuildServiceProvider();
        var states = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        var categories = new Dictionary<string, Func<IEnumerable<IDomainEvent>, object>>(StringComparer.Ordinal)
        {
            [Lab.Ledger.Application.ServiceCollectionExtensions.FundHoldCategory] = FundHold.FromHistory,
            [Lab.Ledger.Application.ServiceCollectionExtensions.CardCategory] = CardPayment.FromHistory,
            [Lab.Ledger.Application.ServiceCollectionExtensions.PayoutCategory] = Payout.FromHistory,
            [Lab.Ledger.Application.ServiceCollectionExtensions.DepositCategory] = TermDeposit.FromHistory,
        };

        LedgerEvents.Where(e => !categories.Keys.Any(e.IsIn)).ShouldBeEmpty();
        foreach (var (category, rebuild) in categories)
        {
            foreach (var stream in Read(sp, LedgerEvents, category).GroupBy(e => e.Stream.Value))
            {
                var state = Canonical.ToNode(rebuild(stream.Select(e => e.Data)))!.AsObject();
                state.Remove("uncommittedEvents");
                states[stream.Key] = state;
            }
        }

        Golden.Verify("ledger-aggregates", states);
    }

    [Fact]
    public async Task Ledger_journals_replayed_into_two_cells_land_and_balance_as_the_golden_says()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Postgres:ConnectionString"] = "Host=unused;Database=control",
            ["Ledger:Cells:shared:ConnectionString"] = "Host=unused;Database=cell_shared",
            ["Ledger:Cells:us-1:ConnectionString"] = "Host=unused;Database=cell_us",
            ["Ledger:Placement:CacheSeconds"] = "0",
            ["Tenants:uk:Settings:Currency"] = "GBP",
            ["Tenants:us:Settings:Currency"] = "USD",
            ["Tenants:us:Settings:Cell"] = "us-1",
        }).Build();
        var topology = LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration))!;
        var cells = new SortedDictionary<string, InMemoryJournalStore>(StringComparer.Ordinal) { ["shared"] = new(), ["us-1"] = new() };
        using var router = new CellRoutedJournalStore(
            new TenantPlacements(new NoMovesDirectory(), topology, TimeProvider.System),
            cells.ToDictionary(c => c.Key, c => (IJournalStore)c.Value),
            cells.ToDictionary(c => c.Key, _ => 4));

        var journals = Corpus.Journals();
        foreach (var j in journals)
        {
            var journal = Journal.Create(j.Reference, j.Tenant, j.Currency, j.Memo, j.At, j.Postings.Select(p => new Lab.Ledger.Domain.Posting(p.Account, p.Amount)));
            journal.IsSuccess.ShouldBeTrue(journal.IsFailure ? $"{j.Reference}: {journal.Error.Code}" : null);
            var posted = await router.PostAsync(journal.Value, default);
            posted.IsSuccess.ShouldBeTrue(posted.IsFailure ? $"{j.Reference}: {posted.Error.Code}" : null);
            posted.Value.ShouldBe(PostOutcome.Posted);
        }

        var tenants = journals.Select(j => j.Tenant).Distinct().Order(StringComparer.Ordinal).ToList();
        var view = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, store) in cells)
        {
            var byTenant = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var tenant in tenants)
            {
                var balances = await store.BalancesAsync(tenant, default);
                if (balances.Count == 0)
                {
                    continue;
                }

                balances.Values.Sum().ShouldBe(0, $"{tenant} in cell {name} does not balance");
                byTenant[tenant] = new SortedDictionary<string, long>(balances.ToDictionary(), StringComparer.Ordinal);
            }

            view[name] = byTenant;
        }

        Golden.Verify("ledger-cells", new { Journals = journals.Count, Cells = view });
    }

    private static T Rehydrate<T>(IEnumerable<IDomainEvent> history) where T : class
    {
        var aggregate = (T)Activator.CreateInstance(typeof(T), nonPublic: true)!;
        typeof(T).GetMethod(nameof(Account.LoadFromHistory))!.Invoke(aggregate, [history]);
        return aggregate;
    }

    private sealed class NoMovesDirectory : ITenantPlacementDirectory
    {
        public Task<TenantPlacement?> FindAsync(string tenant, CancellationToken ct) => Task.FromResult<TenantPlacement?>(null);

        public Task<IReadOnlyList<TenantPlacement>> AllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TenantPlacement>>([]);

        public Task<bool> BeginMoveAsync(string tenant, string from, string to, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> CompleteMoveAsync(string tenant, string from, string to, CancellationToken ct) => Task.FromResult(false);

        public Task AbortMoveAsync(string tenant, string from, CancellationToken ct) => Task.CompletedTask;
    }
}
