using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.EventSourcing;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEventSourcing(this IServiceCollection services, params Assembly[] eventAssemblies)
    {
        services.AddSingleton(new EventTypeRegistry(eventAssemblies));
        services.AddSingleton<EventSerializer>();
        services.AddScoped(typeof(AggregateExecutor<,>));
        return services;
    }

    public static IServiceCollection AddEventSourcedAggregate<TAggregate, TId>(this IServiceCollection services, string category)
        where TAggregate : AggregateRoot<TId>
        where TId : notnull =>
        services.AddScoped<IAggregateRepository<TAggregate, TId>>(sp =>
            new EventSourcedRepository<TAggregate, TId>(sp.GetRequiredService<IEventStore>(), category));
}
