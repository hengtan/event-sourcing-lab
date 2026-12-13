using System.Diagnostics;
using Lab.Accounts.Application;
using Lab.InMemory;

namespace Lab.Accounts.Tests;

public class FreshReadsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static AccountReadModel Model(Guid id, long version, decimal balance) =>
        new(id.ToString(), Guid.NewGuid(), "BRL", balance, version, []);

    private static (FreshReads Sut, InMemoryReadModelStore<AccountReadModel> Store, InProcessAccountChangeNotifier Notifier) Build(TimeSpan maxWait)
    {
        var store = new InMemoryReadModelStore<AccountReadModel>();
        var notifier = new InProcessAccountChangeNotifier();
        return (new FreshReads(store, notifier, ReadYourWritesOptions.Default with { MaxWait = maxWait }, TimeProvider.System), store, notifier);
    }

    private static async Task ProjectAsync(InMemoryReadModelStore<AccountReadModel> store, InProcessAccountChangeNotifier notifier, AccountReadModel model)
    {
        await store.ApplyAsync("accounts-read-model", model.Version, model.Id, _ => model, default);
        await notifier.PublishAsync(AccountChange.Of(model, T0), default);
    }

    [Fact]
    public async Task A_read_model_already_at_the_revision_answers_at_once_without_subscribing_for_long()
    {
        var id = Guid.NewGuid();
        var (sut, store, notifier) = Build(TimeSpan.FromSeconds(5));
        await ProjectAsync(store, notifier, Model(id, 3, 30m));

        var watch = Stopwatch.StartNew();
        var read = await sut.WaitForAsync(id, 2, default);

        read.CaughtUp.ShouldBeTrue();
        read.Model!.Balance.ShouldBe(30m);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        notifier.Watchers(id).ShouldBe(0);
    }

    [Fact]
    public async Task The_wait_ends_on_the_notification_of_the_wanted_revision_well_before_the_bound()
    {
        var id = Guid.NewGuid();
        var (sut, store, notifier) = Build(TimeSpan.FromSeconds(10));
        await ProjectAsync(store, notifier, Model(id, 1, 10m));

        var watch = Stopwatch.StartNew();
        var waiting = sut.WaitForAsync(id, 3, default);
        await Lab.TestSupport.Eventually.Satisfies(() => Task.FromResult(notifier.Watchers(id)), n => n == 1);
        await ProjectAsync(store, notifier, Model(id, 2, 20m));
        waiting.IsCompleted.ShouldBeFalse();
        await ProjectAsync(store, notifier, Model(id, 3, 35m));
        var read = await waiting;

        read.CaughtUp.ShouldBeTrue();
        read.Model!.Balance.ShouldBe(35m);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        notifier.Watchers(id).ShouldBe(0);
    }

    [Fact]
    public async Task A_projection_that_never_catches_up_gives_up_at_the_bound_and_says_where_it_is()
    {
        var id = Guid.NewGuid();
        var (sut, store, notifier) = Build(TimeSpan.FromMilliseconds(300));
        await ProjectAsync(store, notifier, Model(id, 1, 10m));

        var watch = Stopwatch.StartNew();
        var read = await sut.WaitForAsync(id, 2, default);

        read.CaughtUp.ShouldBeFalse();
        read.Model!.Version.ShouldBe(1);
        watch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        notifier.Watchers(id).ShouldBe(0);
    }

    [Fact]
    public async Task An_account_the_projection_has_not_seen_yet_is_waited_for_like_any_other()
    {
        var id = Guid.NewGuid();
        var (sut, store, notifier) = Build(TimeSpan.FromSeconds(10));

        var waiting = sut.WaitForAsync(id, 0, default);
        await Lab.TestSupport.Eventually.Satisfies(() => Task.FromResult(notifier.Watchers(id)), n => n == 1);
        await ProjectAsync(store, notifier, Model(id, 0, 0m));

        (await waiting).CaughtUp.ShouldBeTrue();
    }

    [Fact]
    public async Task A_caller_that_goes_away_cancels_the_wait()
    {
        var id = Guid.NewGuid();
        var (sut, _, _) = Build(TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<OperationCanceledException>(() => sut.WaitForAsync(id, 1, cts.Token));
    }
}
