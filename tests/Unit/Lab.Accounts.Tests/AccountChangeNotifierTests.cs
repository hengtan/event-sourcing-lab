using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;

namespace Lab.Accounts.Tests;

public sealed class AccountChangeNotifierTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static AccountChange Change(Guid id, decimal balance, long revision) => new(id, balance, "BRL", revision, T0.AddMinutes(revision));

    private static async Task<AccountChange> NextAsync(IAccountSubscription subscription)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var change in subscription.ReadAllAsync(cts.Token))
        {
            return change;
        }

        throw new InvalidOperationException("The subscription ended.");
    }

    private static SubscribedEvent Sub(long position, Guid id, long revision, IDomainEvent e) =>
        new(position, StreamId.For("account", id), revision, e, EventMetadata.Empty);

    [Fact]
    public async Task A_watcher_of_an_account_receives_its_changes_and_nobody_elses()
    {
        var notifier = new InProcessAccountChangeNotifier();
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        using var watching = notifier.Subscribe(mine);
        using var elsewhere = notifier.Subscribe(other);

        await notifier.PublishAsync(Change(mine, 10m, 1), default);

        (await NextAsync(watching)).Balance.ShouldBe(10m);
        notifier.Watchers(other).ShouldBe(1);
        using var shortWait = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in elsewhere.ReadAllAsync(shortWait.Token))
            {
            }
        });
    }

    [Fact]
    public async Task Every_watcher_of_the_same_account_receives_the_change()
    {
        var notifier = new InProcessAccountChangeNotifier();
        var id = Guid.NewGuid();
        using var first = notifier.Subscribe(id);
        using var second = notifier.Subscribe(id);

        await notifier.PublishAsync(Change(id, 5m, 2), default);

        (await NextAsync(first)).Revision.ShouldBe(2);
        (await NextAsync(second)).Revision.ShouldBe(2);
    }

    [Fact]
    public async Task A_watcher_that_falls_behind_gets_the_latest_state_not_a_backlog()
    {
        var notifier = new InProcessAccountChangeNotifier();
        var id = Guid.NewGuid();
        using var slow = notifier.Subscribe(id);

        await notifier.PublishAsync(Change(id, 1m, 1), default);
        await notifier.PublishAsync(Change(id, 2m, 2), default);
        await notifier.PublishAsync(Change(id, 3m, 3), default);

        var seen = await NextAsync(slow);
        seen.Revision.ShouldBe(3);
        seen.Balance.ShouldBe(3m);
    }

    [Fact]
    public async Task Disposing_a_subscription_stops_delivery_and_forgets_the_watcher()
    {
        var notifier = new InProcessAccountChangeNotifier();
        var id = Guid.NewGuid();
        var subscription = notifier.Subscribe(id);
        notifier.Watchers(id).ShouldBe(1);

        subscription.Dispose();
        await notifier.PublishAsync(Change(id, 1m, 1), default);

        notifier.Watchers(id).ShouldBe(0);
        var drained = 0;
        await foreach (var _ in subscription.ReadAllAsync(default))
        {
            drained++;
        }

        drained.ShouldBe(0);
    }

    [Fact]
    public async Task Publishing_with_nobody_watching_is_harmless()
    {
        var notifier = new InProcessAccountChangeNotifier();

        await notifier.PublishAsync(Change(Guid.NewGuid(), 1m, 1), default);
    }

    [Fact]
    public async Task The_projection_publishes_the_state_it_just_wrote_after_it_wrote_it()
    {
        var store = new InMemoryReadModelStore<AccountReadModel>();
        var notifier = new InProcessAccountChangeNotifier();
        var projection = new AccountReadModelProjection(store, notifier, HotCaches.Default());
        var id = Guid.NewGuid();
        using var watching = notifier.Subscribe(id);

        await projection.ApplyAsync(Sub(0, id, 0, new AccountOpened(Guid.NewGuid(), T0, id, Guid.NewGuid(), "BRL")), default);
        var opened = await NextAsync(watching);
        await projection.ApplyAsync(Sub(1, id, 1, new MoneyDeposited(Guid.NewGuid(), T0.AddHours(1), 25_000, "BRL", null)), default);
        var deposited = await NextAsync(watching);

        opened.Balance.ShouldBe(0m);
        opened.Revision.ShouldBe(0);
        deposited.Balance.ShouldBe(250m);
        deposited.Currency.ShouldBe("BRL");
        deposited.Revision.ShouldBe(1);
        deposited.OccurredAt.ShouldBe(T0.AddHours(1));
        (await store.GetAsync(id.ToString(), default))!.Balance.ShouldBe(250m);
    }
}
