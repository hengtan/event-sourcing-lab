using System.Text.Json;

namespace Lab.EventSourcing;

public sealed class EventSerializer(EventTypeRegistry registry)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static byte[] Serialize(IDomainEvent @event) =>
        JsonSerializer.SerializeToUtf8Bytes(@event, @event.GetType(), Options);

    public IDomainEvent Deserialize(string eventType, ReadOnlySpan<byte> data) =>
        (IDomainEvent)JsonSerializer.Deserialize(data, registry.TypeOf(eventType), Options)!;

    public static byte[] SerializeMetadata(EventMetadata metadata) =>
        JsonSerializer.SerializeToUtf8Bytes(metadata, Options);

    public static EventMetadata DeserializeMetadata(ReadOnlySpan<byte> data) =>
        data.IsEmpty ? EventMetadata.Empty : JsonSerializer.Deserialize<EventMetadata>(data, Options) ?? EventMetadata.Empty;
}
