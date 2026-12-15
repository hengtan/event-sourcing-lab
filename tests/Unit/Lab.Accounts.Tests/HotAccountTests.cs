using System.Collections.Concurrent;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.Tests;

public class HotAccountTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static ServiceProvider Build(bool queuePerShard = true)
    {
        var services = new ServiceCollection();
        services.AddInMemoryEventStore().AddInMemoryIdempotency().AddAccountsApplication(snapshotEvery: 10);
        services.Replace(ServiceDescriptor.Singleton(HotAccountOptions.Default with { QueuePerShard = queuePerShard }));
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> OpenAsync(IServiceProvider sp, decimal initial = 0m)
    {
        using var scope = sp.CreateScope();
        var open = scope.ServiceProvider.GetRequiredService<ICommandHandler<OpenAccountCommand, Guid>>();
        var id = (await open.HandleAsync(new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()), default)).Value;
        if (initial > 0)
        {
            (await DepositAsync(sp, id, initial, Guid.NewGuid().ToString())).IsSuccess.ShouldBeTrue();
        }

        return id;
    }

    private static async Task<Result<Unit>> DepositAsync(IServiceProvider sp, Guid id, decimal amount, string key, string? reference = null)
    {
        await Task.Yield();
        using var scope = sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<DepositCommand, Unit>>()
            .HandleAsync(new DepositCommand(id, amount, key, reference), default);
    }

    private static async Task<Result<Unit>> WithdrawAsync(IServiceProvider sp, Guid id, decimal amount, string key)
    {
        await Task.Yield();
        using var scope = sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<WithdrawCommand, Unit>>()
            .HandleAsync(new WithdrawCommand(id, amount, key), default);
    }

    private static async Task<T> WithHot<T>(IServiceProvider sp, Func<HotAccounts, Task<T>> use)
    {
        await Task.Yield();
        using var scope = sp.CreateScope();
        return await use(scope.ServiceProvider.GetRequiredService<HotAccounts>());
    }

    private static async Task<AccountView> LedgerOf(IServiceProvider sp, Guid id)
    {
        using var scope = sp.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IAccountLedger>().GetAsync(id, default))!;
    }

    private static Account Opened() => Account.Open(Guid.NewGuid(), Guid.NewGuid(), "BRL", T0).Value;

    [Fact]
    public void Turning_an_account_hot_twice_keeps_the_first_shard_count()
    {
        var account = Opened();

        account.EnableHot(8, T0).IsSuccess.ShouldBeTrue();
        account.EnableHot(16, T0).IsSuccess.ShouldBeTrue();

        account.HotShards.ShouldBe(8);
        account.UncommittedEvents.OfType<HotAccountEnabled>().Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65)]
    public void A_shard_count_outside_two_to_sixty_four_is_refused(int shards) =>
        Opened().EnableHot(shards, T0).Error.ShouldBe(AccountErrors.InvalidShardCount);

    [Fact]
    public void A_sweep_moves_only_what_arrived_since_the_last_one_and_repeating_it_moves_nothing()
    {
        var account = Opened();
        account.EnableHot(2, T0);

        account.SweepShards([new ShardPosition(0, 3, 30m), new ShardPosition(1, 1, 5m)], T0).Value.ShouldBe(35m);
        account.SweepShards([new ShardPosition(0, 3, 30m), new ShardPosition(1, 1, 5m)], T0).Value.ShouldBe(0m);
        account.SweepShards([new ShardPosition(0, 5, 42m)], T0).Value.ShouldBe(12m);

        account.Balance.ShouldBe(47m);
        account.SweptTotal.ShouldBe([42m, 5m]);
        account.UncommittedEvents.OfType<ShardSwept>().Select(e => e.Amount.ToMajor()).ShouldBe([30m, 5m, 12m]);
    }

    [Fact]
    public void A_shard_that_reports_less_than_was_swept_is_refused_and_an_ordinary_account_cannot_be_swept()
    {
        var account = Opened();
        account.SweepShards([new ShardPosition(0, 1, 1m)], T0).Error.ShouldBe(AccountErrors.NotHot);

        account.EnableHot(2, T0);
        account.SweepShards([new ShardPosition(0, 3, 30m)], T0);

        account.SweepShards([new ShardPosition(0, 4, 20m)], T0).Error.ShouldBe(AccountErrors.ShardWentBackwards);
        account.Balance.ShouldBe(30m);
    }

    [Fact]
    public void A_shard_counts_a_token_once_and_refuses_an_amount_its_currency_cannot_hold()
    {
        var shard = AccountShard.Open(Guid.NewGuid(), 0, "BRL", "default", T0);

        shard.Credit(10m, "key:a", null, null, T0).IsSuccess.ShouldBeTrue();
        shard.Credit(10m, "key:a", null, null, T0).IsSuccess.ShouldBeTrue();
        shard.Credit(0.001m, "key:b", null, null, T0).IsFailure.ShouldBeTrue();
        shard.Credit(-1m, "key:c", null, null, T0).Error.ShouldBe(AccountErrors.InvalidAmount);

        shard.Credited.ShouldBe(10m);
    }

    [Fact]
    public void The_router_is_stable_and_stays_inside_the_shard_count()
    {
        var picks = Enumerable.Range(0, 2_000).Select(i => HotShardRouter.ShardFor($"key:{i}", 16)).ToList();

        picks.ShouldAllBe(k => k >= 0 && k < 16);
        picks.Distinct().Count().ShouldBe(16);
        HotShardRouter.ShardFor("key:fixed", 16).ShouldBe(HotShardRouter.ShardFor("key:fixed", 16));
        HotShardRouter.TokenOf("transfer-1:credit", "k").ShouldBe("ref:transfer-1:credit");
        HotShardRouter.TokenOf(null, "k").ShouldBe("key:k");
    }

    [Fact]
    public async Task An_account_with_history_turns_hot_without_touching_its_past_and_a_reference_it_already_holds_stays_a_no_op()
    {
        var sp = Build();
        var id = await OpenAsync(sp, 100m);
        (await DepositAsync(sp, id, 40m, "k-before", "invoice-7")).IsSuccess.ShouldBeTrue();

        (await WithHot(sp, h => h.EnableAsync(id, 4, default))).IsSuccess.ShouldBeTrue();
        (await DepositAsync(sp, id, 40m, "k-after", "invoice-7")).IsSuccess.ShouldBeTrue();
        (await DepositAsync(sp, id, 25m, "k-new")).IsSuccess.ShouldBeTrue();

        var ledger = await LedgerOf(sp, id);
        ledger.Balance.ShouldBe(165m);
        ledger.Version.ShouldBe(3);
        var store = sp.GetRequiredService<IEventStore>();
        (await store.ReadStreamAsync(StreamId.For("account", id), 0, default)).Select(e => e.Data.GetType().Name)
            .ShouldBe([nameof(AccountOpened), nameof(MoneyDeposited), nameof(MoneyDeposited), nameof(HotAccountEnabled)]);
    }

    [Fact]
    public async Task A_debit_larger_than_the_primary_balance_sweeps_the_shards_first_and_never_overdraws()
    {
        var sp = Build();
        var id = await OpenAsync(sp, 10m);
        await WithHot(sp, h => h.EnableAsync(id, 4, default));
        for (var i = 0; i < 8; i++)
        {
            (await DepositAsync(sp, id, 5m, $"credit-{i}")).IsSuccess.ShouldBeTrue();
        }

        (await WithdrawAsync(sp, id, 45m, "payout-1")).IsSuccess.ShouldBeTrue();
        var refused = await WithdrawAsync(sp, id, 10m, "payout-2");

        refused.Error.Code.ShouldBe(AccountErrors.InsufficientFunds.Code);
        (await LedgerOf(sp, id)).Balance.ShouldBe(5m);
        var check = (await WithHot(sp, h => h.ReconcileAsync(id, default)))!;
        check.Healthy.ShouldBeTrue(string.Join(", ", check.Problems));
        check.Primary.ShouldBe(5m);
    }

    [Fact]
    public async Task A_sweep_repeated_or_raced_moves_each_credit_exactly_once()
    {
        var sp = Build();
        var id = await OpenAsync(sp);
        await WithHot(sp, h => h.EnableAsync(id, 8, default));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => DepositAsync(sp, id, 1m, $"c-{i}")));

        var moved = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => WithHot(sp, h => h.SweepAsync(id, default))));
        var again = await WithHot(sp, h => h.SweepAsync(id, default));

        moved.Sum(m => m.Value).ShouldBe(40m);
        again.Value.ShouldBe(0m);
        (await LedgerOf(sp, id)).Balance.ShouldBe(40m);
        (await WithHot(sp, h => h.ReconcileAsync(id, default)))!.Healthy.ShouldBeTrue();
    }

    /// <summary>
    /// Credits, retried credits, credits that repeat a reference, debits and sweeps all race on one hot account, while a checker reconciles it
    /// over and over. Every sample must be healthy, and at the end the account holds exactly what the accepted operations add up to. Half of
    /// the operations wait for the checker's first sample, so at least one sample is always taken while work is still in flight. Without the
    /// queue per shard the credits also race each other on every shard, which is what writers in separate processes do.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Money_is_conserved_under_concurrent_credits_debits_retries_and_sweeps(bool queuePerShard)
    {
        using var metrics = new MetricRecorder();
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var sp = Build(queuePerShard);
            var random = new Random(iteration);
            var id = await OpenAsync(sp, 50m);
            await WithHot(sp, h => h.EnableAsync(id, 2 + (iteration % 7), default));

            var credits = Enumerable.Range(0, 120).Select(i => (Key: $"c-{iteration}-{i}", Amount: i % 10 == 0 ? 1m + (i / 20) : (decimal)random.Next(1, 500) / 100m,
                Reference: i % 10 == 0 ? $"ref-{i / 20}" : null)).ToList();
            var debits = Enumerable.Range(0, 30).Select(i => (Key: $"d-{iteration}-{i}", Amount: (decimal)random.Next(1, 3000) / 100m)).ToList();
            var accepted = new ConcurrentDictionary<string, decimal>();
            var acceptedDebits = new ConcurrentDictionary<string, decimal>();
            await using var checker = BackgroundSampler<HotReconciliation>.Start(async () => (await WithHot(sp, h => h.ReconcileAsync(id, default)))!);
            Task Launch(int index, Func<Task> operation) => index % 2 == 0 ? operation() : checker.RunAfterFirstSampleAsync(operation);

            var work = credits.SelectMany((c, i) => new[] { c, c }.Select(copy => Launch(i, async () =>
            {
                var result = await DepositAsync(sp, id, copy.Amount, copy.Key, copy.Reference);
                if (result.IsSuccess)
                {
                    accepted.TryAdd(copy.Reference is null ? copy.Key : $"ref:{copy.Reference}", copy.Amount);
                }
            }))).Concat(debits.Select((d, i) => Launch(i, async () =>
            {
                if ((await WithdrawAsync(sp, id, d.Amount, d.Key)).IsSuccess)
                {
                    acceptedDebits.TryAdd(d.Key, d.Amount);
                }
            }))).Concat(Enumerable.Range(0, 10).Select(i => Launch(i, () => WithHot(sp, h => h.SweepAsync(id, default)))));

            await Task.WhenAll(work);
            var sampledDuringWork = checker.Count;
            var samples = await checker.StopAsync();
            await WithHot(sp, h => h.SweepAsync(id, default));

            var final = (await WithHot(sp, h => h.ReconcileAsync(id, default)))!;
            var expected = 50m + accepted.Values.Sum() - acceptedDebits.Values.Sum();
            sampledDuringWork.ShouldBeGreaterThan(0);
            samples.Where(s => !s.Healthy).Select(s => string.Join(",", s.Problems)).ShouldBeEmpty();
            final.Healthy.ShouldBeTrue(string.Join(", ", final.Problems));
            final.Reported.ShouldBe(expected, $"iteration {iteration}");
            final.Pending.ShouldBe(0m);
            final.LowestPrimary.ShouldBeGreaterThanOrEqualTo(0m);
            (await LedgerOf(sp, id)).Balance.ShouldBe(expected);
        }

        if (!queuePerShard)
        {
            metrics.Sum("lab.aggregate.concurrency_retries", "aggregate", nameof(AccountShard)).ShouldBeGreaterThan(0);
        }
    }
}
