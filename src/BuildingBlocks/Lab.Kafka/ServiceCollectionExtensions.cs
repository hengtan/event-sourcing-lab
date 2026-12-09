using Lab.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Kafka;

public static class KafkaServiceCollectionExtensions
{
    public static IServiceCollection AddKafkaPublisher(this IServiceCollection services, KafkaOptions options) =>
        services
            .AddSingleton(options)
            .AddSingleton<KafkaMessagePublisher>()
            .AddSingleton<IMessagePublisher>(sp => sp.GetRequiredService<KafkaMessagePublisher>());

    public static IServiceCollection AddKafkaConsumer<THandler>(this IServiceCollection services, KafkaConsumerOptions options)
        where THandler : class, IMessageHandler =>
        services
            .AddSingleton<THandler>()
            .AddHostedService(sp => new KafkaConsumerHost(
                options, sp.GetRequiredService<THandler>(), sp.GetRequiredService<KafkaMessagePublisher>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<KafkaConsumerHost>>()));
}
