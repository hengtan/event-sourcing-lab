using Lab.Application;
using Lab.EventSourcing;
using Lab.Messaging;
using Lab.Projections;
using Lab.Sagas;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.InMemory;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddInMemoryEventStore(this IServiceCollection services) =>
        services
            .AddSingleton<InMemoryEventStore>()
            .AddSingleton<IEventStore>(sp => sp.GetRequiredService<InMemoryEventStore>())
            .AddSingleton<IEventSubscriptionSource>(sp => sp.GetRequiredService<InMemoryEventStore>())
            .AddSingleton<ISnapshotStore, InMemorySnapshotStore>();

    public static IServiceCollection AddInMemoryReadModel<TModel>(this IServiceCollection services) where TModel : class =>
        services.AddSingleton<IReadModelStore<TModel>, InMemoryReadModelStore<TModel>>();

    public static IServiceCollection AddInMemoryCheckpointStore(this IServiceCollection services) =>
        services.AddSingleton<ICheckpointStore, InMemoryCheckpointStore>();

    public static IServiceCollection AddInMemoryIdempotency(this IServiceCollection services) =>
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();

    public static IServiceCollection AddInMemoryMessaging(this IServiceCollection services) =>
        services.AddSingleton<IOutboxStore, InMemoryOutboxStore>().AddSingleton<IInbox, InMemoryInbox>();

    public static IServiceCollection AddInMemorySagaState(this IServiceCollection services) =>
        services.AddSingleton<ISagaStateStore, InMemorySagaStateStore>();
}
