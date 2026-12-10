using Lab.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lab.Auth.Mongo;

public static class ServiceCollectionExtensions
{
    public const string DefaultDatabase = "auth";

    /// <summary>With a Mongo connection (Auth:Revocation:ConnectionString, else Mongo:ConnectionString) every service that points at the same database shares one revocation list. Without one the list stays in the process.</summary>
    public static IServiceCollection AddMongoTokenRevocation(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration["Auth:Revocation:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connection))
        {
            connection = configuration["Mongo:ConnectionString"];
        }

        if (string.IsNullOrWhiteSpace(connection))
        {
            return services;
        }

        var database = configuration["Auth:Revocation:Database"] is { Length: > 0 } named ? named : DefaultDatabase;
        services.AddSingleton<ITokenRevocationStore>(sp =>
            new MongoTokenRevocationStore(new MongoClient(connection), database, sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
