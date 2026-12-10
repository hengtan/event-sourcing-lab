using Lab.Kafka;
using Lab.Messaging;
using Lab.ServiceBus.Simulated;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Messaging.IntegrationTests;

/// <summary>One broker under test. The same contract runs against every rig.</summary>
public interface IBrokerRig : IAsyncDisposable
{
    IMessageBroker Broker { get; }

    string NewDestination();
}

public sealed class KafkaRig : IBrokerRig
{
    private readonly List<string> _topics = [];

    public IMessageBroker Broker { get; } = new KafkaBroker(RequiresInfraFactAttribute.KafkaBootstrap);

    public string NewDestination()
    {
        var topic = "lab.contract." + Guid.NewGuid().ToString("N")[..10];
        _topics.Add(topic);
        _topics.Add(BrokerNames.DeadLetterOf(topic));
        return topic;
    }

    public async ValueTask DisposeAsync()
    {
        if (_topics.Count > 0)
        {
            await KafkaTopics.DeleteAsync(RequiresInfraFactAttribute.KafkaBootstrap, [.. _topics]);
        }

        ((KafkaBroker)Broker).Dispose();
    }
}

public sealed class FakeInProcessRig : IBrokerRig
{
    public FakeInProcessRig() => Broker = new ServiceBusBroker(new InProcessTransport(new ServiceBusEngine(TimeProvider.System)));

    public IMessageBroker Broker { get; }

    public string NewDestination() => "lab.contract." + Guid.NewGuid().ToString("N")[..10];

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The simulator as a separate service, reached over HTTP the way a container would be.</summary>
public sealed class FakeOverHttpRig : IBrokerRig
{
    private readonly WebApplicationFactory<Program> _host = new();
    private readonly HttpClient _client;

    public FakeOverHttpRig()
    {
        _client = _host.CreateClient();
        Broker = new ServiceBusBroker(new HttpTransport(_client));
    }

    public IMessageBroker Broker { get; }

    public string NewDestination() => "lab.contract." + Guid.NewGuid().ToString("N")[..10];

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
    }
}
