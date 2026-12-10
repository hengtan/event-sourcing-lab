using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// Listens to the dead-letter topics and turns every message that gave up into an item in the ops queue, with an owner slot and a deadline.
/// It records where the message came from and what it was, never what it said: the payload may hold personal data, and the queue is read by people.
/// </summary>
public sealed record DeadLetterWatch(string TenantId);

public sealed class DeadLetterOpsHandler(IServiceScopeFactory scopes, DeadLetterWatch watch) : IMessageHandler
{
    public async Task HandleAsync(ConsumedMessage message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var ops = scope.ServiceProvider.GetRequiredService<OpsService>();
        var source = message.Topic.EndsWith(".dlq", StringComparison.Ordinal) ? message.Topic[..^4] : message.Topic;
        await ops.DetectAsync(
            watch.TenantId, OpsItem.DeadLetterKind, message.MessageId.ToString("N"),
            $"A '{message.Type}' message from {source} could not be processed and was set aside. Correlation: {message.CorrelationId ?? "none"}.", ct);
    }
}
