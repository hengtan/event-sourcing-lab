using Lab.InMemory;
using Lab.Sagas;
using Lab.SharedKernel;
using Lab.Transfers.Application;

namespace Lab.Transfers.Tests;

public class TransferSagaTests
{
    private sealed class FakeAccounts : IAccountsGateway
    {
        public Dictionary<Guid, decimal> Balances { get; } = [];
        public HashSet<string> Applied { get; } = [];
        public bool DestinationRejects { get; set; }
        public bool SourceRejects { get; set; }
        public Dictionary<string, Guid?> Counterparties { get; } = [];

        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct)
        {
            if (SourceRejects)
            {
                return Task.FromResult<Result>(Error.BusinessRule("account.insufficient_funds", "no funds"));
            }

            if (Applied.Add(reference))
            {
                Balances[accountId] = Balances.GetValueOrDefault(accountId) - amount;
            }

            return Task.FromResult(Result.Success());
        }

        public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null)
        {
            if (DestinationRejects && reference.EndsWith(":credit", StringComparison.Ordinal))
            {
                return Task.FromResult<Result>(Error.BusinessRule("account.closed", "destination closed"));
            }

            Counterparties[reference] = counterpartyAccountId;
            if (Applied.Add(reference))
            {
                Balances[accountId] = Balances.GetValueOrDefault(accountId) + amount;
            }

            return Task.FromResult(Result.Success());
        }
    }

    private sealed class FakeNotifier(int failures) : ITransferNotifier
    {
        private int _remaining = failures;
        public int Calls { get; private set; }

        public Task<Result> NotifyAsync(TransferContext transfer, string reference, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(_remaining-- > 0 ? Result.Failure(Error.Failure("mail.down", "smtp down")) : Result.Success());
        }
    }

    private static async Task<(SagaInstance Saga, FakeAccounts Accounts, FakeNotifier Notifier, TransferContext Ctx)> Run(
        Action<FakeAccounts>? arrange = null, int notifierFailures = 0)
    {
        var accounts = new FakeAccounts();
        arrange?.Invoke(accounts);
        var notifier = new FakeNotifier(notifierFailures);
        var ctx = new TransferContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 200m);
        accounts.Balances[ctx.FromAccountId] = 500m;

        var orchestrator = new SagaOrchestrator<TransferContext>(
            TransferSaga.Define(accounts, notifier), new InMemorySagaStateStore(), SagaRetryPolicy.Immediate(3), TimeProvider.System);

        return (await orchestrator.RunAsync(ctx.TransferId, ctx, CancellationToken.None), accounts, notifier, ctx);
    }

    [Fact]
    public async Task Happy_path_moves_the_money_and_notifies()
    {
        var (saga, accounts, notifier, ctx) = await Run();

        saga.Status.ShouldBe(SagaStatus.Completed);
        accounts.Balances[ctx.FromAccountId].ShouldBe(300m);
        accounts.Balances[ctx.ToAccountId].ShouldBe(200m);
        notifier.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_credit_names_the_source_as_counterparty_and_every_step_is_timestamped_in_order()
    {
        var (saga, accounts, _, ctx) = await Run();

        accounts.Counterparties.Single(c => c.Key.EndsWith(":credit", StringComparison.Ordinal)).Value.ShouldBe(ctx.FromAccountId);
        saga.StartedAt.ShouldNotBeNull();
        saga.Timeline!.Select(t => t.Entry).ShouldBe(saga.History);
        saga.Timeline!.Select(t => t.At).ShouldBe(saga.Timeline!.Select(t => t.At).OrderBy(x => x));
    }

    [Fact]
    public async Task A_refund_states_no_counterparty()
    {
        var (_, accounts, _, _) = await Run(a => a.DestinationRejects = true);

        accounts.Counterparties.Single(c => c.Key.EndsWith(":refund", StringComparison.Ordinal)).Value.ShouldBeNull();
    }

    [Fact]
    public async Task Closed_destination_refunds_the_source()
    {
        var (saga, accounts, _, ctx) = await Run(a => a.DestinationRejects = true);

        saga.Status.ShouldBe(SagaStatus.Compensated);
        accounts.Balances[ctx.FromAccountId].ShouldBe(500m);
        accounts.Balances.GetValueOrDefault(ctx.ToAccountId).ShouldBe(0m);
    }

    [Fact]
    public async Task Insufficient_funds_fails_before_anything_moved_and_needs_no_refund()
    {
        var (saga, accounts, _, ctx) = await Run(a => a.SourceRejects = true);

        saga.Status.ShouldBe(SagaStatus.Compensated);
        accounts.Balances[ctx.FromAccountId].ShouldBe(500m);
        accounts.Applied.ShouldBeEmpty();
    }

    [Fact]
    public async Task Notification_outage_never_reverses_a_completed_transfer()
    {
        var (saga, accounts, notifier, ctx) = await Run(notifierFailures: 99);

        saga.Status.ShouldBe(SagaStatus.NeedsAttention);
        notifier.Calls.ShouldBe(3);
        accounts.Balances[ctx.FromAccountId].ShouldBe(300m);
        accounts.Balances[ctx.ToAccountId].ShouldBe(200m);
    }

    [Fact]
    public async Task Notification_recovers_after_transient_failures()
    {
        var (saga, _, notifier, _) = await Run(notifierFailures: 2);

        saga.Status.ShouldBe(SagaStatus.Completed);
        notifier.Calls.ShouldBe(3);
    }
}
