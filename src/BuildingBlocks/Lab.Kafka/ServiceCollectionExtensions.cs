using Lab.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lab.Kafka;

public static class KafkaServiceCollectionExtensions
{
    public static IServiceCollection AddKafkaPublisher(this IServiceCollection services, KafkaOptions options) =>
        services
            .AddSingleton(options)
            .AddTopicInitializer(options.BootstrapServers, options.DefaultTopic)
            .AddSingleton<KafkaMessagePublisher>()
            .AddSingleton<IMessagePublisher>(sp => sp.GetRequiredService<KafkaMessagePublisher>());

    public static IServiceCollection AddKafkaConsumer<THandler>(this IServiceCollection services, KafkaConsumerOptions options)
        where THandler : class, IMessageHandler =>
        services
            .AddSingleton<THandler>()
            .AddTopicInitializer(options.BootstrapServers, [.. options.Topics])
            .AddHostedService(sp => new KafkaConsumerHost(
                options, sp.GetRequiredService<THandler>(), sp.GetRequiredService<KafkaMessagePublisher>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<KafkaConsumerHost>>()));

    private static IServiceCollection AddTopicInitializer(this IServiceCollection services, string bootstrapServers, params string[] topics) =>
        services.AddHostedService(sp => new KafkaTopicInitializer(
            bootstrapServers, [.. topics.Where(t => !string.IsNullOrWhiteSpace(t))],
            sp.GetRequiredService<ILogger<KafkaTopicInitializer>>()));
}
