using Lab.Broker;
using Microsoft.Extensions.Logging;
using Lab.Messaging;
using Lab.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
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
    BrokerSettings Broker,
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
        services.AddHostedService(sp => new ServiceInitializer(
            options, sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IMessageBroker>(), [publishTopic, .. subscribed], subscribed,
            sp.GetRequiredService<ILogger<ServiceInitializer>>()));
        services.AddMessageBroker(options.Broker);
        services.AddBrokerPublisher(publishTopic);
        services.AddOutboxRelay();

        foreach (var consumer in routing.ConsumerTypes)
        {
            services.AddSingleton(consumer);
        }

        if (subscribed.Length > 0)
        {
            services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<IMessageBroker>().CreateConsumer(
                new ConsumerOptions(subscribed, options.TopicPrefix + options.Service, 3, TimeSpan.FromMilliseconds(100)),
                new TransactionalMessageHandler(sp.GetRequiredService<PostgresInbox>(), routing.Build(sp), options.Service)));
        }

        return services;
    }

    private sealed class ServiceInitializer(
        ChoreographyOptions options, NpgsqlDataSource dataSource, IMessageBroker broker, IReadOnlyList<string> topics, IReadOnlyList<string> subscribed,
        ILogger<ServiceInitializer> logger)
        : IHostedService, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        private Task _topics = Task.CompletedTask;

        public async Task StartAsync(CancellationToken ct)
        {
            await PostgresDatabase.EnsureExistsAsync(options.PostgresConnectionString, options.Database, ct);
            await PostgresSchema.EnsureAsync(dataSource, ct, options.SchemaDdl);
            var group = options.TopicPrefix + options.Service;
            var topology = new BrokerTopology(topics, [.. subscribed.Select(t => new Subscription(t, group, 3))]);
            _topics = Task.Run(() => BrokerEnsure.UntilAsync(token => broker.EnsureAsync(topology, token), $"Ensuring the topics of {options.Service}", logger, _stopping.Token), CancellationToken.None);
        }

        public async Task StopAsync(CancellationToken ct)
        {
            await _stopping.CancelAsync();
            await _topics.WaitAsync(ct);
        }

        public void Dispose() => _stopping.Dispose();
    }
}
