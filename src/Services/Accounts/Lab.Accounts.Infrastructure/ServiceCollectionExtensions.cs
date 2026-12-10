using EventStore.Client;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Kafka;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Lab.Mongo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// EventStore:Provider = InMemory (default) | EventStoreDb. Mongo:ConnectionString turns on the durable
    /// read models, checkpoints and idempotency. Without it everything stays in memory.
    /// </summary>
    public static IServiceCollection AddAccountsInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.Equals(configuration["EventStore:Provider"], "EventStoreDb", StringComparison.OrdinalIgnoreCase))
        {
            var connection = configuration["EventStore:ConnectionString"]
                ?? throw new InvalidOperationException("EventStore:ConnectionString is required for the EventStoreDb provider.");

            services.AddSingleton(new EventStoreClient(EventStoreClientSettings.Create(connection)));
            services.AddSingleton<IEventStore>(sp => new EventStoreDbEventStore(
                sp.GetRequiredService<EventStoreClient>(), sp.GetRequiredService<EventTypeRegistry>(), sp.GetRequiredService<EventSerializer>()));
            services.AddSingleton<IEventSubscriptionSource>(sp => new EventStoreDbSubscriptionSource(
                sp.GetRequiredService<EventStoreClient>(), sp.GetRequiredService<EventSerializer>()));
            services.AddSingleton<ISnapshotStore>(sp => new EventStoreDbSnapshotStore(sp.GetRequiredService<EventStoreClient>()));
        }
        else
        {
            services.AddInMemoryEventStore();
        }

        var mongo = configuration["Mongo:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(mongo))
        {
            var database = configuration["Mongo:Database"] ?? "accounts";
            services
                .AddMongo(mongo, database)
                .AddMongoReadModel<AccountReadModel>(database, "accounts")
                .AddMongoReadModel<MonthlySpending>(database, "monthly_spending")
                .AddMongoReadModel<HolderAccount>(database, "holder_accounts")
                .AddMongoReadModel<JournalEntry>(database, "journal");
        }
        else
        {
            services
                .AddInMemoryIdempotency()
                .AddInMemoryCheckpointStore()
                .AddInMemoryReadModel<AccountReadModel>()
                .AddInMemoryReadModel<MonthlySpending>()
                .AddInMemoryReadModel<HolderAccount>()
                .AddInMemoryReadModel<JournalEntry>();
        }

        var kafka = configuration["Kafka:BootstrapServers"];
        if (!string.IsNullOrWhiteSpace(kafka))
        {
            services
                .AddKafkaPublisher(new KafkaOptions(kafka, configuration["Kafka:Topic"] ?? AccountTopics.Events))
                .AddAccountsIntegrationPublishing();
        }

        return services;
    }
}
