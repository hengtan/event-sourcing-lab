namespace Lab.EventSourcing;

public readonly record struct StreamId(string Value)
{
    public static StreamId For(string category, object id) => new($"{category}-{id}");

    public override string ToString() => Value;
}
