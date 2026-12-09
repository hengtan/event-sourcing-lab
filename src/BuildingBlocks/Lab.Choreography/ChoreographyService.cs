using Lab.Kafka;
using Lab.Messaging;
using Lab.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lab.Choreography;

/// <param name="Service">Name of the service. Also the consumer group and the inbox consumer name.</param>
/// <param name="PostgresConnectionString">Any database on the server. Only used to create the service's own database.</param>
/// <param name="TopicPrefix">Empty in production. Tests use a unique prefix so runs never share topics.</param>
/// <param name="PublishTopic">The topic this service publishes its outbox to.</param>
/// <param name="SubscribeTopics">Topics of the services whose events this one reacts to.</param>
/// <param name="SchemaDdl">The service's own tables. The outbox and inbox tables are added automatically.</param>
public sealed record ChoreographyOptions(
    string Service,
    string PostgresConnectionString,
    string Database,
    string KafkaBootstrap,
    string TopicPrefix,
    string PublishTopic,
    IReadOnlyList<string> SubscribeTopics,
    string SchemaDdl);

public static class ChoreographyServiceExtensions
{
    /// <summary>
    /// Everything a choreographed service shares: its own database, outbox relay, transactional consumer with inbox, dead letters.
    /// What stays in the service is only its tables, its handlers and its rules.
    /// </summary>
    public static IServiceCollection AddChoreographyService(
        this IServiceCollection services, ChoreographyOptions options, Action<EventDispatcherBuilder> routes)
    {
        var routing = new EventDispatcherBuilder();
        routes(routing);
        var publishTopic = options.TopicPrefix + options.PublishTopic;
        var subscribed = options.SubscribeTopics.Select(t => options.TopicPrefix + t).ToArray();

        services.TryAddSingleton(TimeProvider.System);
        services.AddPostgresMessaging(PostgresDatabase.WithDatabase(options.PostgresConnectionString, options.Database));
        services.AddHostedService(sp => new ServiceInitializer(options, sp.GetRequiredService<NpgsqlDataSource>(), [publishTopic, .. subscribed]));
        services.AddKafkaPublisher(new KafkaOptions(options.KafkaBootstrap, publishTopic));
        services.AddOutboxRelay();

        foreach (var consumer in routing.ConsumerTypes)
        {
            services.AddSingleton(consumer);
        }

        if (subscribed.Length > 0)
        {
            services.AddHostedService(sp => new KafkaConsumerHost(
                new KafkaConsumerOptions(options.KafkaBootstrap, subscribed, options.TopicPrefix + options.Service, 3, TimeSpan.FromMilliseconds(100)),
                new TransactionalMessageHandler(sp.GetRequiredService<PostgresInbox>(), routing.Build(sp), options.Service),
                sp.GetRequiredService<KafkaMessagePublisher>(),
                sp.GetRequiredService<ILogger<KafkaConsumerHost>>()));
        }

        return services;
    }

    private sealed class ServiceInitializer(ChoreographyOptions options, NpgsqlDataSource dataSource, IReadOnlyList<string> topics) : IHostedService
    {
        public async Task StartAsync(CancellationToken ct)
        {
            await PostgresDatabase.EnsureExistsAsync(options.PostgresConnectionString, options.Database, ct);
            await PostgresSchema.EnsureAsync(dataSource, ct, options.SchemaDdl);
            await KafkaTopics.EnsureAsync(options.KafkaBootstrap, [.. topics.SelectMany(t => new[] { t, KafkaConsumerOptions.DeadLetterTopicFor(t) })]);
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
