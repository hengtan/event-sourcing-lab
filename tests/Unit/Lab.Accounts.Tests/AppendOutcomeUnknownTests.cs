using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.Tests;

/// <summary>
/// Once armed, the first append to a stream of the given category lands in the store and then fails as if the event store had not answered
/// in time, which is what the 2026-12-15 CI run caught on a saturated EventStoreDB. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed class CommitThenLoseAnswer(IEventStore inner) : IEventStore
{
    private string? _armedFor;

    public int Lost { get; private set; }

    public void Arm(string category) => _armedFor = category + "-";

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        var revision = await inner.AppendAsync(stream, expected, events, ct);
        if (_armedFor is { } prefix && stream.Value.StartsWith(prefix, StringComparison.Ordinal))
        {
            _armedFor = null;
            Lost++;
            throw new AppendOutcomeUnknownException(stream, expected);
        }

        return revision;
    }
}

public class AppendOutcomeUnknownTests
{
    private static (ServiceProvider Services, CommitThenLoseAnswer Store, InMemoryEventStore Memory) Build()
    {
        var memory = new InMemoryEventStore();
        var store = new CommitThenLoseAnswer(memory);
        var services = new ServiceCollection();
        services.AddInMemoryEventStore().AddInMemoryIdempotency().AddAccountsApplication(snapshotEvery: 10);
        services.Replace(ServiceDescriptor.Singleton(memory));
        services.Replace(ServiceDescriptor.Singleton<IEventStore>(store));
        services.Replace(ServiceDescriptor.Singleton(UnknownOutcomeBudget.Default with { MinBackoff = TimeSpan.Zero, MaxBackoff = TimeSpan.Zero }));
        return (services.BuildServiceProvider(), store, memory);
    }

    private static async Task<TResult> Send<TCommand, TResult>(IServiceProvider sp, TCommand command) where TCommand : ICommand<TResult>
    {
        using var scope = sp.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default)).Value;
    }

    private static async Task<Result<Unit>> Deposit(IServiceProvider sp, Guid id, decimal amount, string key)
    {
        using var scope = sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<DepositCommand, Unit>>().HandleAsync(new DepositCommand(id, amount, key), default);
    }

    private static async Task<Result<Unit>> Withdraw(IServiceProvider sp, Guid id, decimal amount, string key)
    {
        using var scope = sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<WithdrawCommand, Unit>>().HandleAsync(new WithdrawCommand(id, amount, key), default);
    }

    private static async Task<HotReconciliation> Reconcile(IServiceProvider sp, Guid id)
    {
        using var scope = sp.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<HotAccounts>().ReconcileAsync(id, default))!;
    }

    private static async Task<Guid> OpenHotAsync(IServiceProvider sp, decimal initial, int shards)
    {
        var id = await Send<OpenAccountCommand, Guid>(sp, new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()));
        (await Deposit(sp, id, initial, Guid.NewGuid().ToString())).IsSuccess.ShouldBeTrue();
        using var scope = sp.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<HotAccounts>().EnableAsync(id, shards, default)).IsSuccess.ShouldBeTrue();
        return id;
    }

    private static async Task<List<AccountShardCredited>> ShardCredits(InMemoryEventStore memory, Guid id, int shards)
    {
        var credits = new List<AccountShardCredited>();
        for (var k = 0; k < shards; k++)
        {
            var events = await memory.ReadStreamAsync(StreamId.For(HotShardRouter.StreamCategory, AccountShard.IdOf(id, k)), 0, default);
            credits.AddRange(events.Select(e => e.Data).OfType<AccountShardCredited>());
        }

        return credits;
    }

    [Fact]
    public async Task A_hot_credit_committed_but_unanswered_succeeds_once_and_its_repeat_changes_nothing()
    {
        var (sp, store, memory) = Build();
        await using var _ = sp;
        var id = await OpenHotAsync(sp, 100m, 4);
        store.Arm(HotShardRouter.StreamCategory);

        var first = await Deposit(sp, id, 6.83m, "credit-105");

        first.IsSuccess.ShouldBeTrue();
        store.Lost.ShouldBe(1);
        var check = await Reconcile(sp, id);
        check.Healthy.ShouldBeTrue(string.Join(", ", check.Problems));
        check.Reported.ShouldBe(106.83m);
        check.FromEvents.ShouldBe(106.83m);
        (await ShardCredits(memory, id, 4)).Where(c => c.Token == "key:credit-105").ShouldHaveSingleItem().Amount.ToMajor().ShouldBe(6.83m);

        var repeat = await Deposit(sp, id, 6.83m, "credit-105");

        repeat.IsSuccess.ShouldBeTrue();
        (await Reconcile(sp, id)).Reported.ShouldBe(106.83m);
        (await ShardCredits(memory, id, 4)).Count(c => c.Token == "key:credit-105").ShouldBe(1);
    }

    [Fact]
    public async Task A_keyed_withdrawal_committed_but_unanswered_debits_once_and_its_repeat_changes_nothing()
    {
        var (sp, store, memory) = Build();
        await using var _ = sp;
        var id = await OpenHotAsync(sp, 100m, 4);
        var debitId = KeyedEventIds.For(id, "withdraw", "payout-7");
        store.Arm(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory);

        var first = await Withdraw(sp, id, 30m, "payout-7");

        first.IsSuccess.ShouldBeTrue();
        store.Lost.ShouldBe(1);
        var check = await Reconcile(sp, id);
        check.Healthy.ShouldBeTrue(string.Join(", ", check.Problems));
        check.Reported.ShouldBe(70m);
        check.Primary.ShouldBe(70m);
        var stream = StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id);
        (await memory.ReadStreamAsync(stream, 0, default)).Select(e => e.Data).OfType<MoneyWithdrawn>().ShouldHaveSingleItem().EventId.ShouldBe(debitId);

        var repeat = await Withdraw(sp, id, 30m, "payout-7");

        repeat.IsSuccess.ShouldBeTrue();
        (await Reconcile(sp, id)).Reported.ShouldBe(70m);
        (await memory.ReadStreamAsync(stream, 0, default)).Select(e => e.Data).OfType<MoneyWithdrawn>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task A_keyed_deposit_on_an_ordinary_account_committed_but_unanswered_credits_once()
    {
        var (sp, store, memory) = Build();
        await using var _ = sp;
        var id = await Send<OpenAccountCommand, Guid>(sp, new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()));
        store.Arm(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory);

        (await Deposit(sp, id, 6.83m, "deposit-1")).IsSuccess.ShouldBeTrue();
        (await Deposit(sp, id, 6.83m, "deposit-1")).IsSuccess.ShouldBeTrue();

        store.Lost.ShouldBe(1);
        var deposits = (await memory.ReadStreamAsync(StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id), 0, default))
            .Select(e => e.Data).OfType<MoneyDeposited>().ToList();
        deposits.ShouldHaveSingleItem().EventId.ShouldBe(KeyedEventIds.For(id, "deposit", "deposit-1"));
    }

    [Fact]
    public async Task A_sweep_whose_outcome_is_unknown_is_redecided_and_moves_the_money_exactly_once()
    {
        var (sp, store, memory) = Build();
        await using var __ = sp;
        var id = await OpenHotAsync(sp, 10m, 2);
        (await Deposit(sp, id, 5m, "credit-1")).IsSuccess.ShouldBeTrue();
        store.Arm(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory);

        using (var scope = sp.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<HotAccounts>().SweepAsync(id, default)).IsSuccess.ShouldBeTrue();
        }

        store.Lost.ShouldBe(1);
        var check = await Reconcile(sp, id);
        check.Healthy.ShouldBeTrue(string.Join(", ", check.Problems));
        check.Primary.ShouldBe(15m);
        check.Pending.ShouldBe(0m);
        check.Reported.ShouldBe(15m);
        var stream = StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id);
        (await memory.ReadStreamAsync(stream, 0, default)).Select(e => e.Data).OfType<ShardSwept>().Sum(e => e.Amount.ToMajor()).ShouldBe(5m);
    }

    [Fact]
    public async Task A_debit_that_needed_a_sweep_whose_answer_was_lost_debits_once_instead_of_answering_insufficient_funds()
    {
        var (sp, store, memory) = Build();
        await using var __ = sp;
        var id = await OpenHotAsync(sp, 10m, 2);
        (await Deposit(sp, id, 5m, "credit-1")).IsSuccess.ShouldBeTrue();
        store.Arm(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory);

        var first = await Withdraw(sp, id, 12m, "payout-12");

        first.IsSuccess.ShouldBeTrue(first.IsFailure ? first.Error.Code : string.Empty);
        store.Lost.ShouldBe(1);
        var check = await Reconcile(sp, id);
        check.Healthy.ShouldBeTrue(string.Join(", ", check.Problems));
        check.Primary.ShouldBe(3m);
        check.Reported.ShouldBe(3m);
        var stream = StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id);
        var events = (await memory.ReadStreamAsync(stream, 0, default)).Select(e => e.Data).ToList();
        events.OfType<ShardSwept>().Sum(e => e.Amount.ToMajor()).ShouldBe(5m);
        events.OfType<MoneyWithdrawn>().ShouldHaveSingleItem().EventId.ShouldBe(KeyedEventIds.For(id, "withdraw", "payout-12"));

        var repeat = await Withdraw(sp, id, 12m, "payout-12");

        repeat.IsSuccess.ShouldBeTrue();
        (await Reconcile(sp, id)).Primary.ShouldBe(3m);
        (await memory.ReadStreamAsync(stream, 0, default)).Select(e => e.Data).OfType<MoneyWithdrawn>().Count().ShouldBe(1);
    }
}
