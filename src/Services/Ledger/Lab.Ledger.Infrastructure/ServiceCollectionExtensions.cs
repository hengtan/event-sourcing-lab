using EventStore.Client;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Lab.Ledger.Application;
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

        return services;
    }
}

internal sealed class LedgerSchemaInitializer(NpgsqlDataSource dataSource) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => PostgresJournalStore.EnsureAsync(dataSource, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
