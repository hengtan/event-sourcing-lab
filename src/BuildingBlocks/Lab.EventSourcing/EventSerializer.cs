using System.Text.Json;

namespace Lab.EventSourcing;

public sealed class EventSerializer(EventTypeRegistry registry, UpcasterChain? upcasters = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static byte[] Serialize(IDomainEvent @event) =>
        JsonSerializer.SerializeToUtf8Bytes(@event, @event.GetType(), Options);

    /// <summary>True when reading <paramref name="eventType"/> needs the raw payload of the stream's first event, see <see cref="IStreamHeadUpcaster"/>.</summary>
    public bool NeedsStreamHead(string eventType) => upcasters is not null && upcasters.NeedsStreamHead(eventType);

    public IDomainEvent Deserialize(string eventType, ReadOnlySpan<byte> data) => Deserialize(eventType, data, []);

    public IDomainEvent Deserialize(string eventType, ReadOnlySpan<byte> data, ReadOnlySpan<byte> streamHead)
    {
        if (upcasters is not null && upcasters.Handles(eventType))
        {
            var (type, upgraded) = upcasters.Apply(eventType, data, streamHead);
            return (IDomainEvent)JsonSerializer.Deserialize(upgraded, registry.TypeOf(type), Options)!;
        }

        return (IDomainEvent)JsonSerializer.Deserialize(data, registry.TypeOf(eventType), Options)!;
    }

    public static byte[] SerializeMetadata(EventMetadata metadata) =>
        JsonSerializer.SerializeToUtf8Bytes(metadata, Options);

    public static EventMetadata DeserializeMetadata(ReadOnlySpan<byte> data) =>
        data.IsEmpty ? EventMetadata.Empty : JsonSerializer.Deserialize<EventMetadata>(data, Options) ?? EventMetadata.Empty;
}
