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
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// EventStore:Provider = InMemory (default) | EventStoreDb for the deposit and card aggregates.
    /// Postgres:ConnectionString puts the book in Postgres. Without it the book lives in memory.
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
        if (!string.IsNullOrWhiteSpace(postgres))
        {
            services.AddSingleton(_ => NpgsqlDataSource.Create(postgres));
            services.AddSingleton<IJournalStore, PostgresJournalStore>();
            services.AddSingleton<IOpsStore, PostgresOpsStore>();
            services.AddHostedService<LedgerSchemaInitializer>();
        }
        else
        {
            services.AddSingleton<IJournalStore, InMemoryJournalStore>();
            services.AddSingleton<IOpsStore, InMemoryOpsStore>();
        }

        services.AddDeadLetterWatcher(configuration);
        return services.AddBank(configuration);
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

internal sealed class LedgerSchemaInitializer(NpgsqlDataSource dataSource) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await PostgresJournalStore.EnsureAsync(dataSource, cancellationToken);
        await PostgresOpsStore.EnsureAsync(dataSource, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
