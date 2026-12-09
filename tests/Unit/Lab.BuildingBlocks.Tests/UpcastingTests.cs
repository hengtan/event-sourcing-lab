using System.Text;
using System.Text.Json.Nodes;
using Lab.EventSourcing;

namespace Lab.BuildingBlocks.Tests;

[EventType("shape.drawn.v2")]
public sealed record ShapeDrawn(Guid EventId, DateTimeOffset OccurredAt, string Name, string Color) : DomainEvent(EventId, OccurredAt);

[EventType("gadget.made.v3")]
public sealed record GadgetMade(Guid EventId, DateTimeOffset OccurredAt, string Name, string Label, int Weight) : DomainEvent(EventId, OccurredAt);

public class UpcastingTests
{
    private static readonly EventTypeRegistry Registry = new([typeof(ShapeDrawn).Assembly]);

    private static IEventUpcaster V1ToV2 { get; } =
        new DelegateEventUpcaster("shape.drawn.v1", "shape.drawn.v2", p => p["color"] ??= "black");

    private static IEventUpcaster V2Retired { get; } =
        new DelegateEventUpcaster("shape.drawn.v2", "shape.drawn.v3", p => p["sides"] ??= 4);

    private static byte[] Json(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void An_old_event_is_lifted_to_the_current_version_when_read()
    {
        var serializer = new EventSerializer(Registry, new UpcasterChain(Registry, [V1ToV2]));

        var read = serializer.Deserialize("shape.drawn.v1", Json("""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2024-01-01T00:00:00+00:00","name":"box"}"""));

        var shape = read.ShouldBeOfType<ShapeDrawn>();
        shape.Name.ShouldBe("box");
        shape.Color.ShouldBe("black");
    }

    [Fact]
    public void Upcasters_chain_across_several_versions()
    {
        var serializer = new EventSerializer(Registry, new UpcasterChain(Registry,
        [
            new DelegateEventUpcaster("gadget.made.v1", "gadget.made.v2", p => p["label"] = p["name"]!.DeepClone()),
            new DelegateEventUpcaster("gadget.made.v2", "gadget.made.v3", p => p["weight"] ??= 10),
        ]));

        var read = serializer.Deserialize("gadget.made.v1", Json("""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2024-01-01T00:00:00+00:00","name":"cog"}"""));

        var gadget = read.ShouldBeOfType<GadgetMade>();
        gadget.Label.ShouldBe("cog");
        gadget.Weight.ShouldBe(10);
    }

    [Fact]
    public void A_current_event_passes_through_untouched()
    {
        var serializer = new EventSerializer(Registry, new UpcasterChain(Registry, [V1ToV2]));

        var read = serializer.Deserialize("shape.drawn.v2", Json("""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2024-01-01T00:00:00+00:00","name":"box","color":"red"}"""));

        read.ShouldBeOfType<ShapeDrawn>().Color.ShouldBe("red");
    }

    [Fact]
    public void An_upcaster_that_starts_from_a_type_that_still_has_a_class_is_rejected()
    {
        Should.Throw<InvalidOperationException>(() => new UpcasterChain(Registry, [V2Retired]))
            .Message.ShouldContain("still has a class");
    }

    [Fact]
    public void Two_upcasters_from_the_same_version_are_rejected()
    {
        Should.Throw<InvalidOperationException>(() => new UpcasterChain(Registry, [V1ToV2, V1ToV2]))
            .Message.ShouldContain("Two upcasters");
    }

    [Fact]
    public void A_chain_that_ends_at_a_type_without_a_class_is_rejected()
    {
        var dangling = new DelegateEventUpcaster("shape.drawn.v0", "shape.drawn.v1", _ => { });

        Should.Throw<InvalidOperationException>(() => new UpcasterChain(Registry, [dangling]))
            .Message.ShouldContain("has no class");
    }

    [Fact]
    public void A_cycle_is_rejected()
    {
        var a = new DelegateEventUpcaster("x.a", "x.b", _ => { });
        var b = new DelegateEventUpcaster("x.b", "x.a", _ => { });

        Should.Throw<InvalidOperationException>(() => new UpcasterChain(Registry, [a, b]))
            .Message.ShouldContain("cycle");
    }
}
