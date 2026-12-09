using System.Text.Json.Nodes;

namespace Lab.EventSourcing;

/// <summary>
/// Lifts the stored payload of an old event version to the next one. Stored events are never rewritten: the
/// stream keeps the version it was written with and the upcaster runs on every read.
/// </summary>
public interface IEventUpcaster
{
    string FromType { get; }

    string ToType { get; }

    JsonObject Upcast(JsonObject payload);
}

public sealed class DelegateEventUpcaster(string fromType, string toType, Action<JsonObject> change) : IEventUpcaster
{
    public string FromType => fromType;

    public string ToType => toType;

    public JsonObject Upcast(JsonObject payload)
    {
        change(payload);
        return payload;
    }
}

public sealed class UpcasterChain
{
    private readonly Dictionary<string, IEventUpcaster> _byFrom = new(StringComparer.Ordinal);

    public UpcasterChain(EventTypeRegistry registry, IEnumerable<IEventUpcaster> upcasters)
    {
        foreach (var upcaster in upcasters)
        {
            if (registry.IsKnown(upcaster.FromType))
            {
                throw new InvalidOperationException(
                    $"'{upcaster.FromType}' still has a class, so it cannot also be upcast. Retire the old class first.");
            }

            if (!_byFrom.TryAdd(upcaster.FromType, upcaster))
            {
                throw new InvalidOperationException($"Two upcasters start from '{upcaster.FromType}'.");
            }
        }

        foreach (var from in _byFrom.Keys)
        {
            _ = Resolve(from, registry);
        }
    }

    public bool Handles(string eventType) => _byFrom.ContainsKey(eventType);

    public (string Type, byte[] Data) Apply(string eventType, ReadOnlySpan<byte> data)
    {
        var payload = JsonNode.Parse(data)!.AsObject();
        var current = eventType;
        while (_byFrom.TryGetValue(current, out var upcaster))
        {
            payload = upcaster.Upcast(payload);
            current = upcaster.ToType;
        }

        return (current, System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString()));
    }

    private string Resolve(string from, EventTypeRegistry registry)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = from;
        while (_byFrom.TryGetValue(current, out var upcaster))
        {
            if (!seen.Add(current))
            {
                throw new InvalidOperationException($"Upcasters form a cycle at '{current}'.");
            }

            current = upcaster.ToType;
        }

        return registry.IsKnown(current)
            ? current
            : throw new InvalidOperationException($"The upcast chain from '{from}' ends at '{current}', which has no class.");
    }
}
