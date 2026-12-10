using System.Net;
using System.Net.Http.Json;

namespace Lab.ServiceBus.Simulated;

/// <summary>How the adapter reaches a Service Bus: in the same process (tests) or over HTTP to the simulator container.</summary>
public interface IServiceBusTransport
{
    Task EnsureTopicAsync(string topic, CancellationToken ct);

    Task EnsureSubscriptionAsync(string topic, string subscription, SubscriptionSettings settings, CancellationToken ct);

    Task<PublishOutcome> PublishAsync(string topic, BusMessage message, DateTimeOffset? scheduledFor, CancellationToken ct);

    Task<ReceivedMessage?> ReceiveAsync(string topic, string subscription, TimeSpan wait, CancellationToken ct);

    Task CompleteAsync(string lockToken, CancellationToken ct);

    Task AbandonAsync(string lockToken, CancellationToken ct);

    Task DeadLetterAsync(string lockToken, string reason, CancellationToken ct);

    Task<IReadOnlyList<BusMessage>> LogAsync(string topic, CancellationToken ct);
}

public sealed class InProcessTransport(ServiceBusEngine engine) : IServiceBusTransport
{
    public Task EnsureTopicAsync(string topic, CancellationToken ct)
    {
        engine.EnsureTopic(topic);
        return Task.CompletedTask;
    }

    public Task EnsureSubscriptionAsync(string topic, string subscription, SubscriptionSettings settings, CancellationToken ct)
    {
        engine.EnsureSubscription(topic, subscription, settings);
        return Task.CompletedTask;
    }

    public Task<PublishOutcome> PublishAsync(string topic, BusMessage message, DateTimeOffset? scheduledFor, CancellationToken ct) =>
        Task.FromResult(engine.Publish(topic, message, scheduledFor));

    public async Task<ReceivedMessage?> ReceiveAsync(string topic, string subscription, TimeSpan wait, CancellationToken ct)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            if (engine.Receive(topic, subscription) is { } received)
            {
                return received;
            }

            if (DateTime.UtcNow >= until || ct.IsCancellationRequested)
            {
                return null;
            }

            try
            {
                await Task.Delay(20, ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    public Task CompleteAsync(string lockToken, CancellationToken ct)
    {
        engine.Complete(lockToken);
        return Task.CompletedTask;
    }

    public Task AbandonAsync(string lockToken, CancellationToken ct)
    {
        engine.Abandon(lockToken);
        return Task.CompletedTask;
    }

    public Task DeadLetterAsync(string lockToken, string reason, CancellationToken ct)
    {
        engine.DeadLetter(lockToken, reason);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BusMessage>> LogAsync(string topic, CancellationToken ct) => Task.FromResult(engine.Published(topic));
}

public sealed record PublishRequest(BusMessage Message, DateTimeOffset? ScheduledFor);

public sealed record DeadLetterRequest(string Reason);

public sealed record PublishResponse(PublishOutcome Outcome);

public sealed class HttpTransport(HttpClient http) : IServiceBusTransport
{
    public async Task EnsureTopicAsync(string topic, CancellationToken ct) =>
        (await http.PutAsync($"/topics/{Uri.EscapeDataString(topic)}", null, ct)).EnsureSuccessStatusCode();

    public async Task EnsureSubscriptionAsync(string topic, string subscription, SubscriptionSettings settings, CancellationToken ct) =>
        (await http.PutAsJsonAsync($"/topics/{Uri.EscapeDataString(topic)}/subscriptions/{Uri.EscapeDataString(subscription)}", settings, ct)).EnsureSuccessStatusCode();

    public async Task<PublishOutcome> PublishAsync(string topic, BusMessage message, DateTimeOffset? scheduledFor, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"/topics/{Uri.EscapeDataString(topic)}/messages", new PublishRequest(message, scheduledFor), ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PublishResponse>(ct))!.Outcome;
    }

    public async Task<ReceivedMessage?> ReceiveAsync(string topic, string subscription, TimeSpan wait, CancellationToken ct)
    {
        using var response = await http.PostAsync(
            $"/topics/{Uri.EscapeDataString(topic)}/subscriptions/{Uri.EscapeDataString(subscription)}/receive?waitMs={(int)wait.TotalMilliseconds}", null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ReceivedMessage>(ct);
    }

    public Task CompleteAsync(string lockToken, CancellationToken ct) => SettleAsync($"/locks/{lockToken}/complete", null, ct);

    public Task AbandonAsync(string lockToken, CancellationToken ct) => SettleAsync($"/locks/{lockToken}/abandon", null, ct);

    public Task DeadLetterAsync(string lockToken, string reason, CancellationToken ct) => SettleAsync($"/locks/{lockToken}/deadletter", new DeadLetterRequest(reason), ct);

    public async Task<IReadOnlyList<BusMessage>> LogAsync(string topic, CancellationToken ct) =>
        await http.GetFromJsonAsync<List<BusMessage>>($"/topics/{Uri.EscapeDataString(topic)}/log", ct) ?? [];

    private async Task SettleAsync(string url, object? body, CancellationToken ct)
    {
        using var response = body is null ? await http.PostAsync(url, null, ct) : await http.PostAsJsonAsync(url, body, ct);
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            throw new LockLostException("The lock on that message is gone: it expired or was already settled.");
        }

        response.EnsureSuccessStatusCode();
    }
}
