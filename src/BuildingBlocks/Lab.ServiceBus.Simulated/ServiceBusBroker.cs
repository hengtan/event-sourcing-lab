using System.Diagnostics;
using Lab.Messaging;
using Lab.SharedKernel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.ServiceBus.Simulated;

/// <summary>
/// The simulated Service Bus behind the neutral broker interface. A message is received with a lock and settled by what the handler does:
/// success completes it, a failure abandons it, and the broker, not the consumer, dead-letters it once the deliveries run out.
/// </summary>
public sealed class ServiceBusBroker(IServiceBusTransport transport, ILoggerFactory? loggers = null) : IMessageBroker
{
    public string Name => "ServiceBusSimulated";

    public BrokerCapabilities Capabilities { get; } = new(ScheduledDelivery: true, BrokerDeduplication: true, LockExpiryRedelivery: true);

    public async Task EnsureAsync(BrokerTopology topology, CancellationToken ct)
    {
        var topics = topology.Destinations.Concat(topology.Subscriptions.Select(s => s.Destination)).Distinct(StringComparer.Ordinal)
            .SelectMany(t => new[] { t, BrokerNames.DeadLetterOf(t) }).Distinct(StringComparer.Ordinal);
        foreach (var topic in topics)
        {
            await transport.EnsureTopicAsync(topic, ct);
        }

        foreach (var subscription in topology.Subscriptions)
        {
            await transport.EnsureSubscriptionAsync(subscription.Destination, subscription.Group, new SubscriptionSettings(subscription.MaxAttempts), ct);
        }
    }

    public Task PublishAsync(OutboxMessage message, string destination, CancellationToken ct, string? error = null) =>
        PublishCoreAsync(message, destination, null, error, ct);

    public Task PublishAtAsync(OutboxMessage message, string destination, DateTimeOffset at, CancellationToken ct) =>
        PublishCoreAsync(message, destination, at, null, ct);

    public IHostedService CreateConsumer(ConsumerOptions options, IMessageHandler handler) =>
        new ServiceBusConsumerHost(transport, options, handler, loggers?.CreateLogger<ServiceBusConsumerHost>() ?? NullLogger<ServiceBusConsumerHost>.Instance);

    private async Task PublishCoreAsync(OutboxMessage message, string destination, DateTimeOffset? at, string? error, CancellationToken ct)
    {
        using var span = LabTelemetry.Start($"publish {destination}", ActivityKind.Producer, message.TraceParent);
        span?.SetTag("messaging.system", Name);
        span?.SetTag("messaging.destination.name", destination);
        span?.SetTag("messaging.message.type", message.Type);
        span?.SetTag("correlation_id", message.CorrelationId);
        var traceParent = span?.Id ?? message.TraceParent;
        await transport.PublishAsync(
            destination, new BusMessage(message.Id, message.Type, message.Payload, message.Key, message.CorrelationId, traceParent, error), at, ct);
    }
}

public sealed class ServiceBusConsumerHost(IServiceBusTransport transport, ConsumerOptions options, IMessageHandler handler, ILogger<ServiceBusConsumerHost> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var destination in options.Destinations)
        {
            await transport.EnsureTopicAsync(destination, stoppingToken);
            await transport.EnsureSubscriptionAsync(destination, options.Group, new SubscriptionSettings(options.MaxAttempts), stoppingToken);
        }

        await Task.WhenAll(options.Destinations.Select(d => Task.Run(() => RunAsync(d, stoppingToken), stoppingToken)));
    }

    private async Task RunAsync(string destination, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ReceivedMessage? received;
            try
            {
                received = await transport.ReceiveAsync(destination, options.Group, TimeSpan.FromMilliseconds(500), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UnknownEntityException)
            {
                logger.LogWarning(ex, "Service Bus receive failed on {Destination}; retrying.", destination);
                await Task.Delay(options.Delay, CancellationToken.None);
                continue;
            }

            if (received is not null)
            {
                await ProcessAsync(destination, received, ct);
            }
        }
    }

    private async Task ProcessAsync(string destination, ReceivedMessage received, CancellationToken ct)
    {
        var message = received.Message;
        var correlation = message.CorrelationId ?? CorrelationContext.NewId();
        using var span = LabTelemetry.Start($"process {destination}", ActivityKind.Consumer, message.TraceParent);
        span?.SetTag("messaging.system", "ServiceBusSimulated");
        span?.SetTag("messaging.source.name", destination);
        span?.SetTag("messaging.message.type", message.Type);
        span?.SetTag("correlation_id", correlation);
        using var scope = CorrelationContext.Begin(correlation);
        using var logScope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlation });
        var started = Stopwatch.GetTimestamp();

        try
        {
            await handler.HandleAsync(new ConsumedMessage(message.MessageId, message.Type, message.Key, message.Payload, destination, correlation), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SettleAsync(() => transport.AbandonAsync(received.LockToken, CancellationToken.None));
            return;
        }
        catch (Exception ex)
        {
            span?.AddEvent(new ActivityEvent("handler.failed", tags: new ActivityTagsCollection { ["attempt"] = received.DeliveryCount }));
            logger.LogWarning(ex, "Handler failed for {MessageId}, delivery {Attempt}/{Max}.", message.MessageId, received.DeliveryCount, options.MaxAttempts);
            var last = received.DeliveryCount >= options.MaxAttempts;
            if (last)
            {
                span?.SetStatus(ActivityStatusCode.Error, ex.Message);
                LabMetrics.MessageHandled(destination, message.Type, "dead_lettered", started);
            }
            else
            {
                LabMetrics.MessageRetried(destination);
                await Task.Delay(options.Delay * received.DeliveryCount, CancellationToken.None);
            }

            await SettleAsync(() => transport.AbandonAsync(received.LockToken, CancellationToken.None));
            return;
        }

        LabMetrics.MessageHandled(destination, message.Type, "ok", started);
        await SettleAsync(() => transport.CompleteAsync(received.LockToken, CancellationToken.None));
    }

    private async Task SettleAsync(Func<Task> settle)
    {
        try
        {
            await settle();
        }
        catch (LockLostException ex)
        {
            logger.LogWarning(ex, "The lock was lost before the message could be settled; the broker will hand it out again.");
        }
    }
}
