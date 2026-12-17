using EventStore.Client;
using Lab.Banking;
using Lab.Kafka;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Resilience;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// EventStore:Provider = InMemory (default) | EventStoreDb for the deposit and card aggregates.
    /// Postgres:ConnectionString puts the book in Postgres. Without it the book lives in memory.
    /// Postgres:ApplySchemaOnStartup (true by default) has the service create its own tables, which makes it their owner. Set it to false
    /// when the <c>migrate</c> job owns the schema: the service then connects as the least-privilege role the job granted and refuses to
    /// start if that role could change the book (see <see cref="LedgerMigration"/>).
    /// With Postgres, <see cref="BookIntegrityWorker"/> compares every balance with its postings once a day.
    /// </summary>
    public static IServiceCollection AddLedgerInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.Equals(configuration["EventStore:Provider"], "EventStoreDb", StringComparison.OrdinalIgnoreCase))
        {
            var connection = configuration["EventStore:ConnectionString"]
                ?? throw new InvalidOperationException("EventStore:ConnectionString is required for the EventStoreDb provider.");
            services.AddSingleton(new EventStoreClient(EventStoreClientSettings.Create(connection)));
            services.AddSingleton<IEventStore>(sp => new EventStoreDbEventStore(
                sp.GetRequiredService<EventStoreClient>(), sp.GetRequiredService<EventTypeRegistry>(), sp.GetRequiredService<EventSerializer>()));
        }
        else
        {
            services.AddInMemoryEventStore();
        }

        services.AddInMemoryIdempotency();

        var postgres = configuration["Postgres:ConnectionString"];
        var cells = LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration));
        if (!string.IsNullOrWhiteSpace(postgres))
        {
            services.AddSingleton(_ => NpgsqlDataSource.Create(postgres));
            if (cells is null)
            {
                services.AddSingleton<IJournalStore>(sp => new PostgresJournalStore(sp.GetRequiredService<NpgsqlDataSource>(), recordsIdempotency: true));
            }
            else
            {
                services.AddLedgerCells(cells);
            }

            services.AddReplicaReads(configuration, cells is not null);
            services.AddSingleton<IOpsStore, PostgresOpsStore>();
            services.AddSingleton<PostgresFundHoldSchedule>();
            services.AddSingleton<IFundHoldSchedule>(sp => sp.GetRequiredService<PostgresFundHoldSchedule>());
            services.AddLedgerIdempotency(configuration, postgres: true);
            if (configuration.GetValue("Postgres:ApplySchemaOnStartup", true))
            {
                services.AddHostedService(sp => new LedgerSchemaInitializer(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetService<LedgerCells>(), sp.GetService<ITenantPlacementDirectory>()));
            }
            else if (cells is not null)
            {
                throw new InvalidOperationException(
                    "Postgres:ApplySchemaOnStartup = false needs the single journal store: the migrate job does not cover Ledger:Cells, whose schema is still applied on startup.");
            }
            else
            {
                services.AddHostedService(sp => new LedgerPrivilegeGuard(sp.GetRequiredService<NpgsqlDataSource>()));
            }

            services.AddSingleton<IBookIntegrity>(sp => cells is null
                ? new PostgresJournalStore(sp.GetRequiredService<NpgsqlDataSource>())
                : new CellsBookIntegrity(sp.GetRequiredService<LedgerCells>()));
            services.AddScoped<BookIntegrityCheck>();
            var dailyAtUtc = BookIntegrityWorker.ReadDailyAtUtc(configuration);
            services.AddHostedService(sp => new BookIntegrityWorker(
                sp.GetRequiredService<IServiceScopeFactory>(), dailyAtUtc, sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<BookIntegrityWorker>>()));
        }
        else
        {
            services.AddSingleton<IJournalStore, InMemoryJournalStore>();
            services.AddSingleton<IOpsStore, InMemoryOpsStore>();
            services.AddSingleton<IFundHoldSchedule, InMemoryFundHoldSchedule>();
            services.AddLedgerIdempotency(configuration, postgres: false);
        }

        services.AddHostedService<FundHoldExpiryWorker>();
        services.AddInternalReconciliation(configuration);

        services.AddDeadLetterWatcher(configuration);
        return services.AddBank(configuration);
    }

    /// <summary>
    /// Postgres:ReplicaConnectionString points the wallet and statement reads at a streaming replica. Writes stay on the primary, every
    /// successful write answers with X-Commit-Position, and a read that sends it back as X-Min-Position waits up to
    /// Postgres:ReplicaMaxWaitMilliseconds (500 by default) for the replica before it falls back to the primary. Cells are not supported yet.
    /// </summary>
    private static IServiceCollection AddReplicaReads(this IServiceCollection services, IConfiguration configuration, bool cells)
    {
        var replica = configuration["Postgres:ReplicaConnectionString"];
        if (string.IsNullOrWhiteSpace(replica))
        {
            return services;
        }

        if (cells)
        {
            throw new InvalidOperationException("Postgres:ReplicaConnectionString cannot be combined with Ledger:Cells: each cell would need its own replica.");
        }

        var options = new ReplicaReadOptions(
            TimeSpan.FromMilliseconds(configuration.GetValue("Postgres:ReplicaMaxWaitMilliseconds", ReplicaReadOptions.Default.MaxWait.TotalMilliseconds)),
            TimeSpan.FromMilliseconds(configuration.GetValue("Postgres:ReplicaPollMilliseconds", ReplicaReadOptions.Default.PollInterval.TotalMilliseconds)));
        var sampleEvery = TimeSpan.FromSeconds(configuration.GetValue("Postgres:ReplicaLagSampleSeconds", 5d));

        services.AddSingleton(options);
        services.AddSingleton(_ => new ReplicaDataSource(NpgsqlDataSource.Create(replica)));
        services.AddSingleton<IWalPositions>(sp => new PostgresWalPositions(
            sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<ReplicaDataSource>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new ReadYourWritesRouter(sp.GetRequiredService<IWalPositions>(), options, sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new ReplicaRoutedReads(
            sp.GetRequiredService<IJournalStore>(),
            new PostgresJournalStore(sp.GetRequiredService<ReplicaDataSource>().Value),
            sp.GetRequiredService<ReadYourWritesRouter>()));
        services.AddHostedService(sp => new ReplicaLagSampler(sp.GetRequiredService<IWalPositions>(), sampleEvery, sp.GetService<TimeProvider>() ?? TimeProvider.System));
        return services;
    }

    /// <summary>
    /// Ledger:Cells gives each cell its own journal store. The book the application sees routes every call to the tenant's cell, and the
    /// placement directory in the control database (Postgres:ConnectionString) records the moves migrations make.
    /// </summary>
    private static IServiceCollection AddLedgerCells(this IServiceCollection services, LedgerCellTopology topology)
    {
        services.AddSingleton(topology);
        services.AddSingleton(_ => new LedgerCells(topology));
        services.AddSingleton<ITenantPlacementDirectory>(sp => new PostgresTenantPlacementDirectory(sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton(sp => new TenantPlacements(sp.GetRequiredService<ITenantPlacementDirectory>(), topology, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IJournalStore>(sp => new CellRoutedJournalStore(
            sp.GetRequiredService<TenantPlacements>(),
            sp.GetRequiredService<LedgerCells>().Stores.ToDictionary(s => s.Key, s => (IJournalStore)s.Value, StringComparer.Ordinal),
            topology.Cells.ToDictionary(c => c.Key, c => c.Value.MaxConcurrentWrites, StringComparer.Ordinal)));
        return services;
    }

    /// <summary>
    /// Ops:DeadLetterTopics (comma separated, for example orders.events.dlq) and Kafka:BootstrapServers make the ledger watch those topics
    /// and open an ops item for every message that landed there. Without them nothing is watched.
    /// </summary>
    public static IServiceCollection AddDeadLetterWatcher(this IServiceCollection services, IConfiguration configuration)
    {
        var kafka = configuration["Kafka:BootstrapServers"];
        var topics = (configuration["Ops:DeadLetterTopics"] ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (string.IsNullOrWhiteSpace(kafka) || topics.Length == 0)
        {
            return services;
        }

        var tenant = configuration["Ops:DeadLetterTenant"] ?? "default";
        services.AddKafkaPublisher(new KafkaOptions(kafka, topics[0]));
        services.AddSingleton(new DeadLetterWatch(tenant));
        return services.AddKafkaConsumer<DeadLetterOpsHandler>(new KafkaConsumerOptions(kafka, topics, configuration["Ops:DeadLetterGroup"] ?? "ledger-ops-watcher"));
    }

    /// <summary>
    /// One of three shapes (see <see cref="BankConfiguration"/>). Bank:BaseUrl and Bank:ApiKey point the ledger at one bank for every tenant.
    /// Bank:Providers:{name} and Bank:Tenants:{tenant}={name} give each tenant its own bank, each with its own client, timeout, retry,
    /// breaker and bulkhead. With neither, payouts are still accepted and held, and wait for a bank. A configuration in between fails at startup.
    /// </summary>
    public static IServiceCollection AddBank(this IServiceCollection services, IConfiguration configuration)
    {
        var bank = BankConfiguration.Read(configuration, TenantCatalog.From(configuration).Ids);
        services.AddSingleton(bank);
        switch (bank.Mode)
        {
            case BankTopology.Unconfigured:
                services.AddSingleton<IBankingProvider, UnconfiguredBankingProvider>();
                services.AddSingleton<IBankingProviderRegistry>(sp => new SingleBankRegistry(sp.GetRequiredService<IBankingProvider>()));
                return services;
            case BankTopology.OneBank:
                return services.AddSingleBank(bank.Providers[0]);
            default:
                return services.AddRoutedBanks(bank);
        }
    }

    private static IServiceCollection AddSingleBank(this IServiceCollection services, BankProviderSettings settings)
    {
        services.AddSingleton(sp => new ResiliencePipeline(
            new RetryPolicy(new RetryOptions(settings.RetryAttempts, settings.RetryBase)),
            new CircuitBreaker("bank", settings.BreakAfter, settings.BreakFor, sp.GetRequiredService<TimeProvider>()),
            HttpBankingProvider.IsTransient));
        services.AddHttpClient<IBankingProvider, HttpBankingProvider>(client =>
        {
            client.BaseAddress = settings.BaseUrl;
            client.Timeout = settings.Timeout;
            client.DefaultRequestHeaders.Add("X-Api-Key", settings.ApiKey);
        });
        services.AddScoped<IBankingProviderRegistry>(sp => new SingleBankRegistry(sp.GetRequiredService<IBankingProvider>()));
        return services;
    }

    private static IServiceCollection AddRoutedBanks(this IServiceCollection services, BankConfiguration bank)
    {
        foreach (var settings in bank.Providers)
        {
            services.AddHttpClient(BankRegistry.ClientName(settings.Name), client =>
            {
                client.BaseAddress = settings.BaseUrl;
                client.Timeout = settings.Timeout;
                if (settings.Adapter == PaymentsV2BankingProvider.Adapter)
                {
                    PaymentsV2BankingProvider.Authorize(client, settings.ApiKey);
                }
                else
                {
                    client.DefaultRequestHeaders.Add("X-Api-Key", settings.ApiKey);
                }
            });
        }

        services.AddSingleton(sp => new BankRegistry(
            bank.Tenants!,
            bank.Providers.ToDictionary(s => s.Name, s => new BankProviderRuntime(s, sp.GetRequiredService<TimeProvider>()), StringComparer.OrdinalIgnoreCase),
            sp.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton<IBankingProviderRegistry>(sp => sp.GetRequiredService<BankRegistry>());
        return services;
    }
}

internal sealed class LedgerSchemaInitializer(NpgsqlDataSource dataSource, LedgerCells? cells, ITenantPlacementDirectory? placements) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await PostgresOpsStore.EnsureAsync(dataSource, cancellationToken);
        await PostgresFundHoldSchedule.EnsureAsync(dataSource, cancellationToken);
        await PostgresLedgerIdempotencyStore.EnsureAsync(dataSource, cancellationToken);
        if (cells is null || placements is null)
        {
            await PostgresJournalStore.EnsureAsync(dataSource, cancellationToken);
            return;
        }

        await PostgresTenantPlacementDirectory.EnsureAsync(dataSource, cancellationToken);
        await cells.EnsureAsync(cancellationToken);
        cells.Topology.Validate(await placements.AllAsync(cancellationToken));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// With a migrated schema the service applies no DDL. Before it serves anything it reads, from the catalog, what its own role may do, and
/// stops when that role is a superuser, owns a ledger table, is a member of another role, holds a table privilege the migration does not
/// grant, or can create objects, temporary tables included. It also stops when the schema is not there yet, which means the migrate job has
/// not run.
/// </summary>
internal sealed class LedgerPrivilegeGuard(NpgsqlDataSource dataSource) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var who = new NpgsqlCommand("SELECT current_user::text", connection);
        var role = (string)(await who.ExecuteScalarAsync(cancellationToken))!;
        var violations = await LedgerPrivileges.ViolationsAsync(connection, null, role, cancellationToken);
        if (violations.Count > 0)
        {
            throw new InvalidOperationException(
                $"The Ledger will not start: Postgres:ApplySchemaOnStartup is false, so it must connect as the least-privilege role the migrate job grants, but {string.Join("; ", violations)}.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
