using Lab.Accounts.Application;
using Lab.Application;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Sagas;
using Lab.SharedKernel;
using Lab.Transfers.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Replay.Tests;

/// <summary>
/// The histories the corpus is recorded from. Each one goes through the real command handlers, aggregates and sagas, on the in-memory store
/// and a frozen clock, so what lands in the streams is what production code writes. Names, merchants and destinations are invented.
/// </summary>
public static class Scenarios
{
    public static readonly DateTimeOffset Start = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    public sealed record AccountsRecording(EventTypeRegistry Registry, IReadOnlyList<RecordedEvent> Log, Guid LegacyAccount);

    public sealed record LedgerRecording(EventTypeRegistry Registry, IReadOnlyList<RecordedEvent> Log, IReadOnlyList<Journal> Journals);

    public static async Task<AccountsRecording> AccountsAsync()
    {
        var time = new FakeTime(Start);
        var services = new ServiceCollection();
        services.AddInMemoryEventStore().AddInMemoryIdempotency().AddAccountsApplication(snapshotEvery: 50);
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        services.Replace(ServiceDescriptor.Singleton<IEventStore>(sp => new RecordingEventStore(sp.GetRequiredService<InMemoryEventStore>())));
        await using var sp = services.BuildServiceProvider();
        var accounts = new AccountsDriver(sp, time);

        var maria = await accounts.OpenAsync("GBP", "uk");
        var joao = await accounts.OpenAsync("GBP", "uk");
        var mariaSavings = await accounts.OpenAsync("GBP", "uk", sameHolderAs: maria);
        var marketplace = await accounts.OpenAsync("BRL", "br");
        var legacy = await accounts.OpenAsync("BRL", "default");

        await accounts.DepositAsync(maria, 2_980.00m, "salary-2026-01");
        await accounts.DepositAsync(joao, 1_250.00m, "salary-2026-01");
        await accounts.DepositAsync(legacy, 400.00m, "pix-legacy-001");
        await accounts.DepositAsync(legacy, 250.50m, "pix-legacy-002");
        await accounts.CardAsync(maria, 58.20m, "merchant-grocer-01");
        await accounts.CardAsync(maria, 4.35m, "merchant-cafe-02");
        await accounts.WithdrawAsync(joao, 60.00m, "atm-0001");
        await accounts.WithdrawAsync(legacy, 120.00m, "atm-0002");

        await accounts.TransferAsync(maria, joao, 45.00m);
        await accounts.TransferAsync(joao, maria, 30.00m);
        await accounts.TransferAsync(maria, mariaSavings, 300.00m);
        await accounts.TransferAsync(maria, Guid.NewGuid(), 120.00m);
        await accounts.TransferAsync(joao, maria, 99_999.00m);
        await accounts.DepositAsync(legacy, 75.25m, "pix-legacy-003");

        time.Advance(TimeSpan.FromDays(31));
        await accounts.CardAsync(maria, 96.40m, "merchant-energy-03");
        await accounts.CardAsync(joao, 12.99m, "merchant-stream-04");
        await accounts.DepositAsync(maria, 2_980.00m, "salary-2026-02");
        await accounts.TransferAsync(joao, maria, 20.00m);

        await accounts.DepositAsync(marketplace, 5_000.00m, "settlement-0001");
        (await accounts.Hot(h => h.EnableAsync(marketplace, 4, default))).IsSuccess.ShouldBeTrue();
        for (var i = 1; i <= 12; i++)
        {
            await accounts.DepositAsync(marketplace, 10.00m * i + 0.90m, $"sale-{i:D4}");
        }

        (await accounts.Hot(h => h.SweepAsync(marketplace, default))).IsSuccess.ShouldBeTrue();
        for (var i = 13; i <= 16; i++)
        {
            await accounts.DepositAsync(marketplace, 7.50m * i, $"sale-{i:D4}");
        }

        await accounts.WithdrawAsync(marketplace, 900.00m, "payout-run-0001");
        (await accounts.Hot(h => h.SweepAsync(marketplace, default))).IsSuccess.ShouldBeTrue();

        var store = (RecordingEventStore)sp.GetRequiredService<IEventStore>();
        return new AccountsRecording(sp.GetRequiredService<EventTypeRegistry>(), store.Log, legacy);
    }

    public static async Task<LedgerRecording> LedgerAsync()
    {
        var time = new FakeTime(Start);
        var bank = new ScriptedBank();
        var book = new RecordingJournalStore(new Lab.Ledger.Infrastructure.InMemoryJournalStore());
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddInMemoryEventStore().AddInMemoryIdempotency();
        services.Replace(ServiceDescriptor.Singleton<IEventStore>(sp => new RecordingEventStore(sp.GetRequiredService<InMemoryEventStore>())));
        services.AddSingleton<IJournalStore>(book);
        services.AddSingleton<IBankingProvider>(bank);
        services.AddSingleton<IOpsStore, Lab.Ledger.Infrastructure.InMemoryOpsStore>();
        services.AddSingleton<Lab.Ledger.Infrastructure.InMemoryFundHoldSchedule>();
        services.AddSingleton<IFundHoldSchedule>(sp => sp.GetRequiredService<Lab.Ledger.Infrastructure.InMemoryFundHoldSchedule>());
        services.AddLedgerApplication();
        await using var sp = services.BuildServiceProvider();
        var ledger = new LedgerDriver(sp);

        var (ana, bruno, carla) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ledger.Ok<FundWalletCommand, Unit>(new("uk", ana, "GBP", 1_500_00, Key()));
        await ledger.Ok<FundWalletCommand, Unit>(new("uk", bruno, "GBP", 400_00, Key()));
        await ledger.Ok<FundWalletCommand, Unit>(new("us", carla, "USD", 9_000_00, Key()));

        var grocery = await ledger.Ok<AuthorizeCardCommand, Guid>(new("uk", ana, "GBP", 40_00, "merchant-grocer-01", Key()));
        time.Advance(TimeSpan.FromMinutes(5));
        await ledger.Ok<CaptureCardCommand, Unit>(new(grocery, 38_50, Key()));
        time.Advance(TimeSpan.FromHours(2));
        await ledger.Ok<RefundCardCommand, Unit>(new(grocery, Key()));
        (await ledger.Send<SettleCardCommand, Unit>(new(grocery, Key()))).Error.Code.ShouldBe("card.wrong_state");

        var fuel = await ledger.Ok<AuthorizeCardCommand, Guid>(new("uk", bruno, "GBP", 60_00, "merchant-fuel-02", Key()));
        await ledger.Ok<ReverseCardCommand, Unit>(new(fuel, Key()));

        var dinner = await ledger.Ok<AuthorizeCardCommand, Guid>(new("us", carla, "USD", 80_00, "merchant-diner-03", Key()));
        await ledger.Ok<CaptureCardCommand, Unit>(new(dinner, 92_00, Key(), OverCaptureBasisPoints: 2_000));
        await ledger.Ok<SettleCardCommand, Unit>(new(dinner, Key()));

        var hotel = await ledger.Ok<PlaceFundHoldCommand, Guid>(new("uk", ana, "GBP", 200_00, "merchant-hotel-04", 600, Key()));
        var rental = await ledger.Ok<PlaceFundHoldCommand, Guid>(new("us", carla, "USD", 500_00, "merchant-rental-05", 3_600, Key()));
        var deposit = await ledger.Ok<PlaceFundHoldCommand, Guid>(new("uk", bruno, "GBP", 50_00, "merchant-locker-06", 3_600, Key()));
        await ledger.Ok<CaptureFundHoldCommand, Unit>(new(rental, 420_00, Key()));
        await ledger.Ok<ReleaseFundHoldCommand, Unit>(new(deposit, Key()));
        time.Advance(TimeSpan.FromMinutes(11));
        using (var scope = sp.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(default)).ShouldBe(1);
        }

        (await ledger.Send<CaptureFundHoldCommand, Unit>(new(hotel, 10_00, Key()))).Error.Code.ShouldBe("fund_hold.expired");

        bank.Mode = BankMode.Pending;
        var rent = await ledger.Ok<RequestPayoutCommand, Guid>(new("uk", ana, "GBP", 300_00, "dest-uk-0001", Key()));
        await ledger.Ok<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, rent.ToString("N"), "tr_1", 300_00, "GBP", "evt_0001"));
        bank.Mode = BankMode.SettleNow;
        await ledger.Ok<RequestPayoutCommand, Guid>(new("us", carla, "USD", 1_000_00, "dest-us-0002", Key()));
        bank.Mode = BankMode.Reject;
        await ledger.Ok<RequestPayoutCommand, Guid>(new("uk", bruno, "GBP", 100_00, "dest-closed-0003", Key()));

        var term = await ledger.Ok<OpenDepositCommand, Guid>(new("uk", ana, "GBP", 500_00, 30, 200, "merchant-bank-07", Key()));
        var early = await ledger.Ok<OpenDepositCommand, Guid>(new("us", carla, "USD", 2_000_00, 90, 150, "merchant-bank-08", Key()));
        (await ledger.Send<OpenDepositCommand, Guid>(new("uk", bruno, "GBP", 5_000_00, 30, 200, "merchant-bank-07", Key()))).Error.Code.ShouldBe("ledger.insufficient_funds");
        time.Advance(TimeSpan.FromDays(10));
        await ledger.Ok<RedeemDepositCommand, Unit>(new(early, Key()));
        time.Advance(TimeSpan.FromDays(21));
        await ledger.Ok<RedeemDepositCommand, Unit>(new(term, Key()));

        var store = (RecordingEventStore)sp.GetRequiredService<IEventStore>();
        return new LedgerRecording(sp.GetRequiredService<EventTypeRegistry>(), store.Log, book.Posted);
    }

    private static string Key() => Guid.NewGuid().ToString();

    private sealed class AccountsDriver(IServiceProvider sp, FakeTime time)
    {
        private readonly Dictionary<Guid, Guid> _holders = [];

        public async Task<Guid> OpenAsync(string currency, string tenant, Guid? sameHolderAs = null)
        {
            var holder = sameHolderAs is { } other ? _holders[other] : Guid.NewGuid();
            var id = await Ok<OpenAccountCommand, Guid>(new(holder, currency, Key(), tenant));
            _holders[id] = holder;
            return id;
        }

        public Task<Unit> DepositAsync(Guid account, decimal amount, string reference) =>
            Ok<DepositCommand, Unit>(new(account, amount, Key(), reference));

        public Task<Unit> WithdrawAsync(Guid account, decimal amount, string reference) =>
            Ok<WithdrawCommand, Unit>(new(account, amount, Key(), reference));

        public Task<Unit> CardAsync(Guid account, decimal amount, string merchant) =>
            Ok<AuthorizeCardPurchaseCommand, Unit>(new(account, amount, merchant, Key(), $"card:{merchant}"));

        /// <summary>The real transfer saga, wired to the handlers in process the way the Transfers service reaches them over HTTP.</summary>
        public async Task TransferAsync(Guid from, Guid to, decimal amount)
        {
            time.Advance(TimeSpan.FromMinutes(7));
            var orchestrator = new SagaOrchestrator<TransferContext>(
                TransferSaga.Define(new InProcessAccounts(this), new SilentNotifier()), new InMemorySagaStateStore(), SagaRetryPolicy.Immediate(3), time);
            var transfer = new TransferContext(Guid.NewGuid(), from, to, amount);
            await orchestrator.RunAsync(transfer.TransferId, transfer, default);
        }

        public async Task<T> Hot<T>(Func<HotAccounts, Task<T>> use)
        {
            time.Advance(TimeSpan.FromMinutes(3));
            using var scope = sp.CreateScope();
            return await use(scope.ServiceProvider.GetRequiredService<HotAccounts>());
        }

        public async Task<Result<TResult>> Send<TCommand, TResult>(TCommand command) where TCommand : ICommand<TResult>
        {
            time.Advance(TimeSpan.FromMinutes(1));
            using var scope = sp.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
        }

        private async Task<TResult> Ok<TCommand, TResult>(TCommand command) where TCommand : ICommand<TResult>
        {
            var result = await Send<TCommand, TResult>(command);
            result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.Code : null);
            return result.Value;
        }
    }

    private sealed class InProcessAccounts(AccountsDriver accounts) : IAccountsGateway
    {
        public async Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
            Plain(await accounts.Send<TransferOutCommand, Unit>(new(accountId, destinationAccountId, amount, reference)));

        public async Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
            Plain(await accounts.Send<DepositCommand, Unit>(new(accountId, amount, reference, reference, counterpartyAccountId)));

        private static Result Plain(Result<Unit> result) => result.IsSuccess ? Result.Success() : result.Error;
    }

    private sealed class SilentNotifier : ITransferNotifier
    {
        public Task<Result> NotifyAsync(TransferContext transfer, string reference, CancellationToken ct) => Task.FromResult(Result.Success());
    }

    private sealed class LedgerDriver(IServiceProvider sp)
    {
        public async Task<Result<TResult>> Send<TCommand, TResult>(TCommand command) where TCommand : ICommand<TResult>
        {
            using var scope = sp.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
        }

        public async Task<TResult> Ok<TCommand, TResult>(TCommand command) where TCommand : ICommand<TResult>
        {
            var result = await Send<TCommand, TResult>(command);
            result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.Code : null);
            return result.Value;
        }
    }
}
