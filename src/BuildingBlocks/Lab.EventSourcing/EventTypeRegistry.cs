using System.Reflection;

namespace Lab.EventSourcing;

public sealed class UnknownEventTypeException(string name) : Exception($"Unknown event type '{name}'.");

public sealed class EventTypeRegistry
{
    private readonly Dictionary<Type, string> _names = [];
    private readonly Dictionary<string, Type> _types = new(StringComparer.Ordinal);

    public EventTypeRegistry(IEnumerable<Assembly> assemblies)
    {
        foreach (var type in assemblies.SelectMany(a => a.GetTypes()))
        {
            if (type.IsAbstract || !typeof(IDomainEvent).IsAssignableFrom(type))
            {
                continue;
            }

            var attribute = type.GetCustomAttribute<EventTypeAttribute>()
                ?? throw new InvalidOperationException($"{type.FullName} must declare [EventType(\"...\")].");

            if (!_types.TryAdd(attribute.Name, type))
            {
                throw new InvalidOperationException($"Duplicate event type name '{attribute.Name}'.");
            }

            _names[type] = attribute.Name;
        }
    }

    public string NameOf(Type type) =>
        _names.TryGetValue(type, out var name) ? name : throw new UnknownEventTypeException(type.FullName ?? type.Name);

    public bool IsKnown(string name) => _types.ContainsKey(name);

    public Type TypeOf(string name) =>
        _types.TryGetValue(name, out var type) ? type : throw new UnknownEventTypeException(name);
}
