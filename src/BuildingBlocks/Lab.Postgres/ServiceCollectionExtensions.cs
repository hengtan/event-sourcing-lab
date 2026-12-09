using Lab.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Lab.Postgres;

public static class PostgresServiceCollectionExtensions
{
    public static IServiceCollection AddPostgresMessaging(this IServiceCollection services, string connectionString) =>
        services
            .AddSingleton(_ => NpgsqlDataSource.Create(connectionString))
            .AddSingleton<IPostgresUnitOfWork, PostgresUnitOfWork>()
            .AddSingleton<IOutboxStore, PostgresOutboxStore>()
            .AddSingleton<PostgresInbox>()
            .AddSingleton<IInbox>(sp => sp.GetRequiredService<PostgresInbox>());
}
