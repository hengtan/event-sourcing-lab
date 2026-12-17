using System.Diagnostics;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;

namespace Lab.Accounts.Tests;

/// <summary>
/// The card purchase is the one free-text door a customer could push a card number through. A card number or track data in the merchant
/// or the reference is rejected before the span is tagged, so it reaches no event, no integration message and no trace (docs/ESCOPO-PCI.md).
/// </summary>
public sealed class PciScopeTests : IDisposable
{
    private const string Pan = "4111111111111111";
    private readonly List<Activity> _stopped = [];
    private readonly ActivityListener _listener;

    public PciScopeTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (_stopped) { _stopped.Add(a); } },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    public static TheoryData<string, string?> CardDataAttempts => new()
    {
        { $"Padaria {Pan}", null },
        { "4111 1111 1111 1111", null },
        { "Padaria Central", Pan },
        { "Padaria Central", "5555-5555-5555-4444" },
        { ";4111111111111111=25121010000000000000?", null },
        { "%B4111111111111111^DOE/JOHN^2512101000000000000000000000000?", null },
    };

    private List<string> TracesOf(Guid account)
    {
        lock (_stopped)
        {
            return [.. _stopped
                .Where(a => a.TagObjects.Any(t => t.Value?.ToString() == account.ToString()))
                .SelectMany(a => a.TagObjects.Select(t => $"{t.Key}={t.Value}").Append(a.DisplayName).Concat(a.Events.Select(e => e.Name)))];
        }
    }

    private static async Task<(InMemoryEventStore Store, AuthorizeCardPurchaseHandler Handler, Guid Id)> OpenWithBalanceAsync()
    {
        var store = new InMemoryEventStore();
        var executor = new AggregateExecutor<Account, Guid>(new EventSourcedRepository<Account, Guid>(store, "account"));
        var id = Guid.NewGuid();
        (await executor.CreateAsync(Account.Open(id, Guid.NewGuid(), "BRL", DateTimeOffset.UtcNow).Value, null, default)).IsSuccess.ShouldBeTrue();
        (await new DepositHandler(executor, TimeProvider.System).HandleAsync(new DepositCommand(id, 500m, "deposit", null), default)).IsSuccess.ShouldBeTrue();
        return (store, new AuthorizeCardPurchaseHandler(executor, TimeProvider.System), id);
    }

    private static async Task<List<string>> EverythingStoredAsync(InMemoryEventStore store, Guid id)
    {
        var stream = StreamId.For("account", id);
        var events = await store.ReadStreamAsync(stream, 0, default);
        var stored = events.Select(e => JsonSerializer.Serialize(e.Data, e.Data.GetType()) + JsonSerializer.Serialize(e.Metadata)).ToList();
        var published = events
            .Select((e, i) => AccountIntegrationMapper.Map(new SubscribedEvent(i, stream, e.Revision, e.Data, e.Metadata)))
            .OfType<Lab.Messaging.OutboxMessage>()
            .Select(m => JsonSerializer.Serialize(m));
        return [.. stored, .. published];
    }

    [Theory]
    [MemberData(nameof(CardDataAttempts))]
    public async Task Card_data_in_the_merchant_or_the_reference_is_rejected_and_lands_in_no_event_message_or_trace(string merchant, string? reference)
    {
        var (store, handler, id) = await OpenWithBalanceAsync();

        var result = await handler.HandleAsync(new AuthorizeCardPurchaseCommand(id, 10m, merchant, "card-1", reference), default);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("card.data_rejected");
        result.Error.Message.ShouldNotContain("4111");
        (await store.ReadStreamAsync(StreamId.For("account", id), 0, default)).Count.ShouldBe(2);
        var everything = (await EverythingStoredAsync(store, id)).Concat(TracesOf(id)).ToList();
        everything.ShouldNotBeEmpty();
        everything.ShouldAllBe(text => !CardData.Contains(text));
    }

    [Fact]
    public void The_domain_rejects_card_data_even_when_a_caller_skips_the_handler()
    {
        var account = Account.Open(Guid.NewGuid(), Guid.NewGuid(), "BRL", DateTimeOffset.UtcNow).Value;
        account.Deposit(100m, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();

        account.AuthorizeCardPurchase(10m, $"Loja {Pan}", DateTimeOffset.UtcNow).Error.Code.ShouldBe("card.data_rejected");
        account.AuthorizeCardPurchase(10m, "Loja", DateTimeOffset.UtcNow, Pan).Error.Code.ShouldBe("card.data_rejected");
        account.UncommittedEvents.OfType<CardPurchaseAuthorized>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_whole_card_flow_with_ordinary_values_leaves_no_card_data_in_events_messages_or_traces()
    {
        var (store, handler, id) = await OpenWithBalanceAsync();

        (await handler.HandleAsync(new AuthorizeCardPurchaseCommand(id, 120m, "Padaria Central", "card-1", "pedido-2026-12-16-0001"), default))
            .IsSuccess.ShouldBeTrue();
        (await handler.HandleAsync(new AuthorizeCardPurchaseCommand(id, 30m, "Mercado 24h", "card-2", null), default)).IsSuccess.ShouldBeTrue();

        var everything = (await EverythingStoredAsync(store, id)).Concat(TracesOf(id)).ToList();
        everything.ShouldContain(text => text.Contains("Padaria Central", StringComparison.Ordinal));
        everything.ShouldAllBe(text => !CardData.Contains(text));
    }
}
