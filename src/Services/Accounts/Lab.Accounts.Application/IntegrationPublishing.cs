using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Messaging;
using Lab.Projections;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.Application;

public static class AccountIntegrationMapper
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The message id is the domain event id: stable across redeliveries, which is what lets consumers deduplicate.</summary>
    public static OutboxMessage? Map(SubscribedEvent e)
    {
        var accountId = AccountKeys.IdOf(e.Stream);
        (string Type, object Data)? mapped = e.Data switch
        {
            AccountOpened x => (AccountEventTypes.Opened, new AccountOpenedData(x.HolderId, x.Currency)),
            MoneyDeposited x => (AccountEventTypes.MoneyDeposited, new MoneyMovedData(x.Amount.ToMajor(), x.Reference)),
            MoneyWithdrawn x => (AccountEventTypes.MoneyWithdrawn, new MoneyMovedData(x.Amount.ToMajor(), x.Reference)),
            MoneyTransferred x => (AccountEventTypes.MoneyTransferred, new MoneyTransferredData(x.Amount.ToMajor(), x.DestinationAccountId, x.Reference)),
            CardPurchaseAuthorized x => (AccountEventTypes.CardPurchaseAuthorized, new CardPurchaseData(x.Amount.ToMajor(), x.Merchant, x.Reference)),
            _ => null,
        };

        if (mapped is not { } m)
        {
            return null;
        }

        var envelope = new AccountIntegrationEvent(
            e.Data.EventId, m.Type, Guid.Parse(accountId), e.Revision, e.Data.OccurredAt, JsonSerializer.SerializeToElement(m.Data, Json));
        return new OutboxMessage(e.Data.EventId, m.Type, JsonSerializer.Serialize(envelope, Json), accountId, e.Data.OccurredAt, e.Metadata.CorrelationId);
    }
}

/// <summary>
/// Publishes the stream to the broker. The event store already is the outbox, so there is no second write to keep in step:
/// publish first, then move the checkpoint. A crash between the two re-sends the event, and its stable id dedupes it downstream.
/// </summary>
public sealed class AccountsIntegrationPublisher(ICheckpointStore checkpoints, IMessagePublisher publisher) : IProjection
{
    public const string ProjectionName = "accounts-integration-publisher";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => checkpoints.GetAsync(Name, ct);

    public async Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
    {
        if (AccountIntegrationMapper.Map(e) is { } message)
        {
            await publisher.PublishAsync(message, ct);
        }

        await checkpoints.SaveAsync(Name, e.Position, ct);
    }

    public Task ResetAsync(CancellationToken ct) => checkpoints.ResetAsync(Name, ct);
}

public static class IntegrationPublishingExtensions
{
    public static IServiceCollection AddAccountsIntegrationPublishing(this IServiceCollection services) =>
        services.AddProjection<AccountsIntegrationPublisher>(ServiceCollectionExtensions.StreamCategory);
}
