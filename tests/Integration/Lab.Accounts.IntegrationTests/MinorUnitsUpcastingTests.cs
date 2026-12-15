using System.Text;
using EventStore.Client;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.TestSupport;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// Old events appended straight into a real EventStoreDB, the way the store holds them from before minor units, then read through the
/// store adapter the service uses. Every stream gets a fresh id in a category no projection follows: a stream that fails closed in the
/// account category would stop every projection of the service that reads it, which is the point of failing closed but not of this suite.
/// </summary>
public class MinorUnitsUpcastingTests
{
    private static (EventStoreClient Client, EventStoreDbEventStore Store) Connect()
    {
        var client = new EventStoreClient(EventStoreClientSettings.Create(RequiresInfraFactAttribute.EventStoreConnection));
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        return (client, new EventStoreDbEventStore(client, registry, new EventSerializer(registry, new UpcasterChain(registry, AccountUpcasters.All))));
    }

    private const string Category = "minorunitscheck";

    private static async Task<StreamId> AppendRawAsync(EventStoreClient client, params (string Type, string Json)[] events)
    {
        var stream = new StreamId($"{Category}-{Guid.CreateVersion7():N}");
        await client.AppendToStreamAsync(
            stream.Value, StreamState.NoStream,
            events.Select(e => new EventData(Uuid.NewUuid(), e.Type, Encoding.UTF8.GetBytes(e.Json), "{}"u8.ToArray())));
        return stream;
    }

    private static string Opened(string currency) =>
        $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-01T09:00:00+00:00","accountId":"{{Guid.CreateVersion7()}}","holderId":"{{Guid.CreateVersion7()}}","currency":"{{currency}}","tenantId":"default"}""";

    private static string Withdrawn(string amount) =>
        $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-02T09:00:00+00:00","amount":{{amount}},"reference":null}""";

    [RequiresInfraFact(2113)]
    public async Task A_read_that_starts_after_the_first_event_fetches_it_for_the_currency()
    {
        var (client, store) = Connect();
        await using var _ = client;
        var stream = await AppendRawAsync(client,
            ("account.opened.v1", Opened("JPY")), ("account.money-withdrawn.v1", Withdrawn("1500")), ("account.money-withdrawn.v1", Withdrawn("7")));

        var tail = await store.ReadStreamAsync(stream, 2, default);

        var withdrawn = tail.Single().Data.ShouldBeOfType<MoneyWithdrawn>();
        withdrawn.AmountMinor.ShouldBe(7);
        withdrawn.Currency.ShouldBe("JPY");
        var whole = await store.ReadStreamAsync(stream, 0, default);
        whole.Select(e => e.Data).OfType<MoneyWithdrawn>().Select(e => e.AmountMinor).ShouldBe([1_500L, 7L]);
    }

    [RequiresInfraFact(2113)]
    public async Task The_newest_shard_credit_reads_its_running_total_in_minor_units()
    {
        var (client, store) = Connect();
        await using var _ = client;
        var opened = $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-01T09:00:00+00:00","accountId":"{{Guid.CreateVersion7()}}","shard":0,"currency":"KWD","tenantId":"default"}""";
        var credited = $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-02T09:00:00+00:00","amount":0.125,"total":10.125,"token":"t-1","reference":null}""";
        var stream = await AppendRawAsync(client, ("account-shard.opened.v1", opened), ("account-shard.credited.v1", credited));

        var last = (await store.ReadLastAsync(stream, default))!.Data.ShouldBeOfType<AccountShardCredited>();

        last.AmountMinor.ShouldBe(125);
        last.TotalMinor.ShouldBe(10_125);
        last.Currency.ShouldBe("KWD");
    }

    [RequiresInfraFact(2113)]
    public async Task When_the_first_event_is_truncated_away_a_later_event_with_a_currency_is_not_taken_as_the_head()
    {
        var (client, store) = Connect();
        await using var _ = client;
        var current = $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-02T09:00:00+00:00","amountMinor":100,"currency":"BRL","reference":null}""";
        var stream = await AppendRawAsync(client,
            ("account.opened.v1", Opened("BRL")), ("account.money-withdrawn.v2", current), ("account.money-withdrawn.v1", Withdrawn("10.50")));
        await client.SetStreamMetadataAsync(stream.Value, StreamState.Any, new StreamMetadata(truncateBefore: StreamPosition.FromInt64(1)));

        var fromStart = await Should.ThrowAsync<EventUpcastException>(() => store.ReadStreamAsync(stream, 0, default));
        await Should.ThrowAsync<EventUpcastException>(() => store.ReadStreamAsync(stream, 2, default));
        await Should.ThrowAsync<EventUpcastException>(() => store.ReadLastAsync(stream, default));

        fromStart.Reason.ShouldContain("first event of the stream");
    }

    [RequiresInfraFact(2113)]
    public async Task A_stored_amount_finer_than_the_currency_fails_closed_and_nothing_is_rounded()
    {
        var (client, store) = Connect();
        await using var _ = client;
        var stream = await AppendRawAsync(client,
            ("account.opened.v1", Opened("BRL")), ("account.money-withdrawn.v1", Withdrawn("10.00")), ("account.money-withdrawn.v1", Withdrawn("0.005")));

        var fromStart = await Should.ThrowAsync<EventUpcastException>(() => store.ReadStreamAsync(stream, 0, default));
        var fromTail = await Should.ThrowAsync<EventUpcastException>(() => store.ReadLastAsync(stream, default));

        fromStart.Reason.ShouldContain("money.too_many_decimals");
        fromTail.EventType.ShouldBe("account.money-withdrawn.v1");
        await Should.ThrowAsync<EventUpcastException>(() => store.ReadStreamAsync(stream, 2, default));
    }
}
