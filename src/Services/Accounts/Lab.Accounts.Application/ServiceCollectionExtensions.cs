using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.Projections;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.Application;

public static class ServiceCollectionExtensions
{
    public const string StreamCategory = "account";

    public static IServiceCollection AddAccountsApplication(this IServiceCollection services, int snapshotEvery = 50, bool runProjections = true) =>
        services
            .AddEventSourcing(typeof(Account).Assembly)
            .AddEventUpcasters(AccountUpcasters.All)
            .AddSnapshottedAggregate<Account, Guid, AccountState>(StreamCategory, snapshotEvery)
            .AddSnapshottedAggregate<AccountShard, string, AccountShardState>(HotShardRouter.StreamCategory, snapshotEvery)
            .AddSingleton(HotAccountOptions.Default)
            .AddSingleton(UnknownOutcomeBudget.Default)
            .AddSingleton<HotAccountDirectory>()
            .AddScoped<HotAccounts>()
            .AddHostedService<HotAccountSweeper>()
            .AddCommandHandler<OpenAccountCommand, Guid, OpenAccountHandler>()
            .AddCommandHandler<DepositCommand, Unit, DepositHandler>()
            .AddCommandHandler<WithdrawCommand, Unit, WithdrawHandler>()
            .AddCommandHandler<AuthorizeCardPurchaseCommand, Unit, AuthorizeCardPurchaseHandler>()
            .AddCommandHandler<TransferOutCommand, Unit, TransferOutHandler>()
            .AddSingleton(HotReadCacheOptions.Default)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IHotReadCache, InMemoryHotReadCache>()
            .AddSingleton<FailOpenHotReadCache>()
            .AddSingleton<HotReadFlights>()
            .AddSingleton<IAccountChangeNotifier, InProcessAccountChangeNotifier>()
            .AddScoped<IAccountQueries, AccountQueries>()
            .AddScoped<IAccountLedger, AccountLedger>()
            .AddScoped<IJournalQueries, JournalQueries>()
            .AddSingleton(ReadYourWritesOptions.Default)
            .AddSingleton<FreshReads>()
            .AddSingleton<ITenantEventFeedStore, InMemoryTenantEventFeedStore>()
            .AddSingleton<TenantEventFeed>()
            .AddSingleton(StatementExportOptions.Default)
            .AddSingleton<IStatementExportStore, InMemoryStatementExportStore>()
            .AddSingleton<IExportObjectStore, UnavailableExportObjectStore>()
            .AddSingleton<StatementExports>()
            .AddSingleton<StatementExportProcessor>()
            .AddHostedService<StatementExportWorker>()
            .AddSingleton(KycDocumentOptions.Default)
            .AddSingleton<IKycDocumentStore, InMemoryKycDocumentStore>()
            .AddSingleton<IKycObjectStore, UnavailableKycObjectStore>()
            .AddSingleton<IKycDocumentScanner, FakeKycDocumentScanner>()
            .AddSingleton<KycDocuments>()
            .AddSingleton<KycScanProcessor>()
            .AddHostedService<KycScanWorker>()
            .AddSingleton<IStatementSearchStore, InMemoryStatementSearchStore>()
            .AddSingleton<IStatementSearchLanguage, PlatformSearchLanguage>()
            .AddSingleton<StatementSearch>()
            .AddSingleton(MerchantAutocompleteOptions.Default)
            .AddSingleton<MerchantAutocomplete>()
            .AddDemoTenantCatalogUnlessConfigured()
            .AddSingleton<ITenantAnalyticsStore, InMemoryTenantAnalyticsStore>()
            .AddSingleton<TenantAnalytics>()
            .AddProjectionHost(runProjections)
            .AddProjection<AccountReadModelProjection>(StreamCategory)
            .AddProjection<MonthlySpendingProjection>(StreamCategory)
            .AddProjection<HolderAccountsProjection>(StreamCategory)
            .AddProjection<JournalProjection>(StreamCategory)
            .AddProjection<TenantEventFeedProjection>(StreamCategory)
            .AddProjection<StatementSearchProjection>(StreamCategory)
            .AddProjection<AccountAnalyticsProjection>(StreamCategory)
            .AddProjection<ShardAnalyticsProjection>(HotShardRouter.StreamCategory)
            .AddProjection<HotShardProjection>(HotShardRouter.StreamCategory);

    /// <summary>The host registers the catalog it read from configuration; a bare composition, such as the replay suite, gets the demo one.</summary>
    private static IServiceCollection AddDemoTenantCatalogUnlessConfigured(this IServiceCollection services)
    {
        services.TryAddSingleton(TenantCatalog.Demo());
        return services;
    }
}
