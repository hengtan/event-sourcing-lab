using EventStore.Client;
using Lab.Banking;
using Lab.Kafka;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Resilience;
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
    /// Bank:BaseUrl and Bank:ApiKey point the ledger at a bank. Without them payouts are still accepted and held, and wait for a bank.
    /// Bank:RetryAttempts, Bank:BreakAfter and Bank:BreakSeconds tune the retry and the breaker.
    /// </summary>
    public static IServiceCollection AddBank(this IServiceCollection services, IConfiguration configuration)
    {
        var baseUrl = configuration["Bank:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return services.AddSingleton<IBankingProvider, UnconfiguredBankingProvider>();
        }

        services.AddSingleton(sp => new ResiliencePipeline(
            new RetryPolicy(new RetryOptions(configuration.GetValue("Bank:RetryAttempts", 4), TimeSpan.FromMilliseconds(configuration.GetValue("Bank:RetryBaseMs", 200)))),
            new CircuitBreaker("bank", configuration.GetValue("Bank:BreakAfter", 5), TimeSpan.FromSeconds(configuration.GetValue("Bank:BreakSeconds", 30)), sp.GetRequiredService<TimeProvider>()),
            HttpBankingProvider.IsTransient));
        services.AddHttpClient<IBankingProvider, HttpBankingProvider>(client =>
        {
            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(configuration.GetValue("Bank:TimeoutSeconds", 10));
            client.DefaultRequestHeaders.Add("X-Api-Key", configuration["Bank:ApiKey"] ?? string.Empty);
        });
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
