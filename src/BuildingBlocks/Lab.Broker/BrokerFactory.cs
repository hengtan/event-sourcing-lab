using Lab.Kafka;
using Lab.Messaging;
using Lab.ServiceBus.Simulated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lab.Broker;

public static class BrokerFactory
{
    public static IMessageBroker Create(BrokerSettings settings, ILoggerFactory? loggers = null) =>
        settings.Provider switch
        {
            BrokerProviders.Kafka => new KafkaBroker(settings.KafkaBootstrap, loggers, settings.KafkaPartitions),
            BrokerProviders.ServiceBusSimulated => new ServiceBusBroker(new HttpTransport(NewClient(settings)), loggers),
            _ => throw new InvalidOperationException(
                $"Unknown Broker:Provider '{settings.Provider}'. Use {BrokerProviders.Kafka} or {BrokerProviders.ServiceBusSimulated}."),
        };

    /// <summary>Registers the broker as a singleton the host disposes. The last registration wins, so a test can swap it.</summary>
    public static IServiceCollection AddMessageBroker(this IServiceCollection services, BrokerSettings settings) =>
        services.AddSingleton(settings).AddSingleton(sp => Create(settings, sp.GetService<ILoggerFactory>()));

    public static IServiceCollection AddBrokerPublisher(this IServiceCollection services, string destination)
    {
        services.RemoveAll<IMessagePublisher>();
        return services.AddSingleton<IMessagePublisher>(sp => new BrokerPublisher(sp.GetRequiredService<IMessageBroker>(), destination));
    }

    private static HttpClient NewClient(BrokerSettings settings) =>
        new(settings.ServiceBusHandler ?? new SocketsHttpHandler(), disposeHandler: settings.ServiceBusHandler is null)
        {
            BaseAddress = new Uri(settings.ServiceBusUrl),
            Timeout = TimeSpan.FromSeconds(30),
        };
}
