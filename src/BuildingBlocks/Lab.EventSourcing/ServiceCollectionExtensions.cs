using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.EventSourcing;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEventSourcing(this IServiceCollection services, params Assembly[] eventAssemblies)
    {
        services.AddSingleton(new EventTypeRegistry(eventAssemblies));
        services.AddSingleton(sp => new UpcasterChain(sp.GetRequiredService<EventTypeRegistry>(), sp.GetServices<IEventUpcaster>()));
        services.AddSingleton<EventSerializer>();
        services.AddScoped(typeof(AggregateExecutor<,>));
        return services;
    }

    public static IServiceCollection AddEventUpcasters(this IServiceCollection services, IEnumerable<IEventUpcaster> upcasters)
    {
        foreach (var upcaster in upcasters)
        {
            services.AddSingleton(upcaster);
        }

        return services;
    }

    public static IServiceCollection AddEventSourcedAggregate<TAggregate, TId>(this IServiceCollection services, string category)
        where TAggregate : AggregateRoot<TId>
        where TId : notnull =>
        services.AddScoped<IAggregateRepository<TAggregate, TId>>(sp =>
            new EventSourcedRepository<TAggregate, TId>(sp.GetRequiredService<IEventStore>(), category));

    public static IServiceCollection AddSnapshottedAggregate<TAggregate, TId, TState>(
        this IServiceCollection services, string category, int every)
        where TAggregate : AggregateRoot<TId>, ISnapshotable<TState>
        where TId : notnull
        where TState : class =>
        services.AddScoped<IAggregateRepository<TAggregate, TId>>(sp =>
            new SnapshottingRepository<TAggregate, TId, TState>(
                sp.GetRequiredService<IEventStore>(),
                sp.GetRequiredService<ISnapshotStore>(),
                category,
                every,
                sp.GetService<Microsoft.Extensions.Logging.ILogger<SnapshottingRepository<TAggregate, TId, TState>>>()));
}
