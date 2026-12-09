using Lab.Application;
using Lab.Projections;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lab.Mongo;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMongo(this IServiceCollection services, string connectionString, string database)
    {
        MongoConventions.Register();
        services.AddSingleton<IMongoClient>(_ => new MongoClient(connectionString));
        services.AddSingleton<IIdempotencyStore>(sp =>
            new MongoIdempotencyStore(sp.GetRequiredService<IMongoClient>(), database, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICheckpointStore>(sp => new MongoCheckpointStore(sp.GetRequiredService<IMongoClient>(), database));
        return services;
    }

    public static IServiceCollection AddMongoReadModel<TModel>(
        this IServiceCollection services, string database, string collection) where TModel : class =>
        services.AddSingleton<IReadModelStore<TModel>>(sp =>
            new MongoReadModelStore<TModel>(sp.GetRequiredService<IMongoClient>(), database, collection));
}
