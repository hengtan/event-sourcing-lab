using Lab.ServiceBus.Simulated;
using Shouldly;

namespace Lab.BuildingBlocks.Tests;

public sealed class ServiceBusEngineTests
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private const string Topic = "orders";
    private const string Group = "billing";

    private readonly ManualClock _clock = new();

    private ServiceBusEngine Engine(SubscriptionSettings? settings = null, params string[] extraGroups)
    {
        var engine = new ServiceBusEngine(_clock);
        engine.EnsureTopic(Topic);
        engine.EnsureTopic(Topic + ".dlq");
        engine.EnsureSubscription(Topic, Group, settings);
        foreach (var group in extraGroups)
        {
            engine.EnsureSubscription(Topic, group, settings);
        }

        return engine;
    }

    private static BusMessage Message(Guid? id = null, string payload = "{}") => new(id ?? Guid.NewGuid(), "order.placed.v1", payload, "k1", "corr-1", null);

    [Fact]
    public void A_received_message_is_locked_and_not_handed_out_twice()
    {
        var engine = Engine();
        engine.Publish(Topic, Message());

        var first = engine.Receive(Topic, Group);
        first.ShouldNotBeNull();
        first.DeliveryCount.ShouldBe(1);
        engine.Receive(Topic, Group).ShouldBeNull();
    }

    [Fact]
    public void Complete_removes_the_message_for_good()
    {
        var engine = Engine();
        engine.Publish(Topic, Message());

        engine.Complete(engine.Receive(Topic, Group)!.LockToken);

        _clock.Advance(TimeSpan.FromHours(1));
        engine.Receive(Topic, Group).ShouldBeNull();
        engine.Stats().Active.ShouldBe(0);
    }

    [Fact]
    public void Abandon_makes_the_message_available_again_with_a_higher_delivery_count()
    {
        var engine = Engine();
        engine.Publish(Topic, Message());

        engine.Abandon(engine.Receive(Topic, Group)!.LockToken);

        var again = engine.Receive(Topic, Group);
        again.ShouldNotBeNull();
        again.DeliveryCount.ShouldBe(2);
    }

    [Fact]
    public void An_expired_lock_redelivers_the_message_and_the_stale_token_is_rejected()
    {
        var engine = Engine(new SubscriptionSettings(10, TimeSpan.FromSeconds(30)));
        engine.Publish(Topic, Message());
        var first = engine.Receive(Topic, Group)!;

        _clock.Advance(TimeSpan.FromSeconds(31));

        Should.Throw<LockLostException>(() => engine.Complete(first.LockToken));
        var second = engine.Receive(Topic, Group);
        second.ShouldNotBeNull();
        second.DeliveryCount.ShouldBe(2);
        second.LockToken.ShouldNotBe(first.LockToken);
        engine.Stats().LocksExpired.ShouldBe(1);
    }

    [Fact]
    public void A_lock_cannot_be_settled_twice()
    {
        var engine = Engine();
        engine.Publish(Topic, Message());
        var token = engine.Receive(Topic, Group)!.LockToken;

        engine.Complete(token);

        Should.Throw<LockLostException>(() => engine.Complete(token));
        Should.Throw<LockLostException>(() => engine.Abandon(token));
    }

    [Fact]
    public void The_broker_dead_letters_a_message_once_the_deliveries_run_out()
    {
        var engine = Engine(new SubscriptionSettings(3));
        engine.Publish(Topic, Message(payload: "{\"x\":1}"));

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var received = engine.Receive(Topic, Group)!;
            received.DeliveryCount.ShouldBe(attempt);
            engine.Abandon(received.LockToken);
        }

        engine.Receive(Topic, Group).ShouldBeNull();
        engine.Stats().DeadLettered.ShouldBe(1);
        var dead = engine.Published(Topic + ".dlq").ShouldHaveSingleItem();
        dead.Error.ShouldBe("MaxDeliveryCountExceeded");
        dead.Payload.ShouldBe("{\"x\":1}");
    }

    [Fact]
    public void Dead_lettering_by_the_consumer_carries_the_reason()
    {
        var engine = Engine();
        engine.Publish(Topic, Message());

        engine.DeadLetter(engine.Receive(Topic, Group)!.LockToken, "poison");

        engine.Published(Topic + ".dlq").ShouldHaveSingleItem().Error.ShouldBe("poison");
        engine.Receive(Topic, Group).ShouldBeNull();
    }

    [Fact]
    public void A_dead_letter_is_dropped_when_the_dlq_topic_does_not_exist()
    {
        var engine = new ServiceBusEngine(_clock);
        engine.EnsureSubscription(Topic, Group);
        engine.Publish(Topic, Message());

        engine.DeadLetter(engine.Receive(Topic, Group)!.LockToken, "poison");

        engine.Published(Topic + ".dlq").ShouldBeEmpty();
        engine.Stats().DeadLettered.ShouldBe(1);
    }

    [Fact]
    public void A_duplicate_message_id_inside_the_window_is_dropped_and_after_it_is_accepted()
    {
        var engine = Engine();
        var id = Guid.NewGuid();

        engine.Publish(Topic, Message(id)).ShouldBe(PublishOutcome.Accepted);
        engine.Publish(Topic, Message(id)).ShouldBe(PublishOutcome.Duplicate);
        engine.Stats().Duplicates.ShouldBe(1);
        engine.Stats().Active.ShouldBe(1);

        _clock.Advance(TimeSpan.FromMinutes(11));
        engine.Publish(Topic, Message(id)).ShouldBe(PublishOutcome.Accepted);
        engine.Stats().Active.ShouldBe(2);
    }

    [Fact]
    public void A_scheduled_message_is_invisible_until_its_time()
    {
        var engine = Engine();
        engine.Publish(Topic, Message(), _clock.GetUtcNow().AddMinutes(5));

        engine.Receive(Topic, Group).ShouldBeNull();
        _clock.Advance(TimeSpan.FromMinutes(5));
        engine.Receive(Topic, Group).ShouldNotBeNull();
    }

    [Fact]
    public void Every_subscription_gets_its_own_copy()
    {
        var engine = Engine(null, "shipping");
        engine.Publish(Topic, Message());

        var a = engine.Receive(Topic, Group)!;
        var b = engine.Receive(Topic, "shipping")!;
        engine.Complete(a.LockToken);

        engine.Receive(Topic, "shipping").ShouldBeNull();
        engine.Complete(b.LockToken);
        engine.Stats().Completed.ShouldBe(2);
    }

    [Fact]
    public void A_subscription_created_later_does_not_see_earlier_messages()
    {
        var engine = Engine();
        engine.Publish(Topic, Message());

        engine.EnsureSubscription(Topic, "late");

        engine.Receive(Topic, "late").ShouldBeNull();
        engine.Receive(Topic, Group).ShouldNotBeNull();
    }

    [Fact]
    public void Messages_come_out_in_publish_order()
    {
        var engine = Engine();
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
        {
            engine.Publish(Topic, Message(id));
        }

        var received = new List<Guid>();
        while (engine.Receive(Topic, Group) is { } m)
        {
            received.Add(m.Message.MessageId);
            engine.Complete(m.LockToken);
        }

        received.ShouldBe(ids);
    }

    [Fact]
    public void Publishing_or_receiving_on_an_unknown_entity_fails_loudly()
    {
        var engine = new ServiceBusEngine(_clock);

        Should.Throw<UnknownEntityException>(() => engine.Publish("nowhere", Message()));
        Should.Throw<UnknownEntityException>(() => engine.Receive("nowhere", Group));
    }

    [Fact]
    public void The_published_log_keeps_what_travelled_even_after_it_was_consumed()
    {
        var engine = Engine();
        var id = Guid.NewGuid();
        engine.Publish(Topic, Message(id));
        engine.Complete(engine.Receive(Topic, Group)!.LockToken);

        engine.Published(Topic).ShouldHaveSingleItem().MessageId.ShouldBe(id);
    }
}
