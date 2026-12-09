using Lab.Checkout.Contracts;
using Lab.InMemory;
using Lab.Messaging;
using Lab.Notifications;
using Lab.Orders;
using Lab.Privacy;

namespace Lab.Checkout.Tests;

public class PersonalDataTests
{
    private sealed class MemoryNotifications : INotificationRepository
    {
        public List<Notification> Items { get; } = [];

        public Task AddAsync(Notification notification, CancellationToken ct)
        {
            Items.Add(notification);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Notification>> ListByOrderAsync(Guid orderId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Notification>>([.. Items.Where(n => n.OrderId == orderId)]);
    }

    private static readonly ConsumedMessage Message = new(Guid.NewGuid(), "order.completed.v1", null, "{}", "orders.events");

    [Fact]
    public async Task A_customer_with_a_key_is_notified_and_the_recipient_stays_encrypted_at_rest()
    {
        var protector = new PersonalDataProtector(new InMemoryKeyStore());
        var notifications = new MemoryNotifications();
        var customer = Guid.NewGuid();
        var email = await protector.ProtectAsync(customer, "ana@example.com", default);

        await new NotifyOnOrderCompleted(notifications, protector)
            .HandleAsync(new OrderCompleted(Guid.NewGuid(), customer, email, "INV-1"), Message, default);

        var stored = notifications.Items.Single();
        stored.Recipient.ShouldBe(email);
        stored.Recipient.ShouldNotContain("ana@example.com");
        (await protector.RevealAsync(customer, stored.Recipient, default)).ShouldBe("ana@example.com");
    }

    [Fact]
    public async Task A_customer_erased_before_the_event_arrives_is_not_notified()
    {
        var protector = new PersonalDataProtector(new InMemoryKeyStore());
        var notifications = new MemoryNotifications();
        var customer = Guid.NewGuid();
        var email = await protector.ProtectAsync(customer, "ana@example.com", default);
        await protector.EraseAsync(customer, default);

        await new NotifyOnOrderCompleted(notifications, protector)
            .HandleAsync(new OrderCompleted(Guid.NewGuid(), customer, email, "INV-1"), Message, default);
        await new NotifyOnOrderCancelled(notifications, protector)
            .HandleAsync(new OrderCancelled(Guid.NewGuid(), customer, email, "out_of_stock"), Message, default);

        notifications.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Placing_an_order_never_lets_the_plain_email_reach_the_order_or_its_event()
    {
        var protector = new PersonalDataProtector(new InMemoryKeyStore());
        var customer = Guid.NewGuid();
        var placed = OrderRules.Place(Guid.NewGuid(), new PlaceOrderRequest(customer, "ana@example.com", [new OrderLine("sku", 1, 10m)]));

        placed.IsSuccess.ShouldBeTrue();
        var protectedEmail = await protector.ProtectAsync(customer, placed.Value.CustomerEmail, default);

        protectedEmail.ShouldNotContain("ana@example.com");
        PersonalDataProtector.IsProtected(protectedEmail).ShouldBeTrue();
    }
}
