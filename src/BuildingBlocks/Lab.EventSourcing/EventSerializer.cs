using System.Text.Json;

namespace Lab.EventSourcing;

public sealed class EventSerializer(EventTypeRegistry registry, UpcasterChain? upcasters = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static byte[] Serialize(IDomainEvent @event) =>
        JsonSerializer.SerializeToUtf8Bytes(@event, @event.GetType(), Options);

    public IDomainEvent Deserialize(string eventType, ReadOnlySpan<byte> data)
    {
        if (upcasters is not null && upcasters.Handles(eventType))
        {
            var (type, upgraded) = upcasters.Apply(eventType, data);
            return (IDomainEvent)JsonSerializer.Deserialize(upgraded, registry.TypeOf(type), Options)!;
        }

        return (IDomainEvent)JsonSerializer.Deserialize(data, registry.TypeOf(eventType), Options)!;
    }

    public static byte[] SerializeMetadata(EventMetadata metadata) =>
        JsonSerializer.SerializeToUtf8Bytes(metadata, Options);

    public static EventMetadata DeserializeMetadata(ReadOnlySpan<byte> data) =>
        data.IsEmpty ? EventMetadata.Empty : JsonSerializer.Deserialize<EventMetadata>(data, Options) ?? EventMetadata.Empty;
}
