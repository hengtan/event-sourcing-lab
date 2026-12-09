using EventStore.Client;
using Lab.Accounts.Application;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAccountsInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var provider = configuration["EventStore:Provider"] ?? "InMemory";

        if (string.Equals(provider, "EventStoreDb", StringComparison.OrdinalIgnoreCase))
        {
            var connection = configuration["EventStore:ConnectionString"]
                ?? throw new InvalidOperationException("EventStore:ConnectionString is required for the EventStoreDb provider.");

            services.AddSingleton(new EventStoreClient(EventStoreClientSettings.Create(connection)));
            services.AddSingleton<IEventStore>(sp => new EventStoreDbEventStore(
                sp.GetRequiredService<EventStoreClient>(),
                sp.GetRequiredService<EventTypeRegistry>(),
                sp.GetRequiredService<EventSerializer>()));
        }
        else
        {
            services.AddInMemoryEventStore();
        }

        return services
            .AddInMemoryIdempotency()
            .AddScoped<IAccountReader, EventSourcedAccountReader>();
    }
}
