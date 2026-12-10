using EventStore.Client;
using Lab.Banking;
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
            services.AddHostedService<LedgerSchemaInitializer>();
        }
        else
        {
            services.AddSingleton<IJournalStore, InMemoryJournalStore>();
        }

        return services.AddBank(configuration);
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
    public Task StartAsync(CancellationToken cancellationToken) => PostgresJournalStore.EnsureAsync(dataSource, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
