using Lab.Application;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Ledger.Tests;

public sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public enum BankMode
{
    Pending,
    SettleNow,
    Unavailable,
    Reject,
    TimeoutAfterSend,
    Garbage,
    UnknownStatus,
    WrongAmount,
}

/// <summary>A bank whose answer the test chooses. Like a real one it returns the same transfer when the same reference comes twice.</summary>
public sealed class ScriptedBank : IBankingProvider
{
    private readonly Dictionary<string, BankTransfer> _byReference = [];

    public BankMode Mode { get; set; } = BankMode.Pending;

    public int Calls { get; private set; }

    public IReadOnlyCollection<BankTransfer> Transfers => _byReference.Values;

    public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct)
    {
        Calls++;
        switch (Mode)
        {
            case BankMode.Unavailable:
                throw new BankUnavailableException("down");
            case BankMode.Reject:
                throw new BankRejectedException("bank.destination_closed", "closed");
            case BankMode.Garbage:
                throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnreadableBody, "garbage");
        }

        if (!_byReference.TryGetValue(request.Reference, out var transfer))
        {
            transfer = new BankTransfer($"tr_{_byReference.Count + 1}", request.Reference, Mode == BankMode.SettleNow ? BankTransferStatus.Settled : BankTransferStatus.Pending, request.AmountMinor, request.Currency);
            _byReference[request.Reference] = transfer;
        }

        return Mode switch
        {
            BankMode.TimeoutAfterSend => throw new BankUnavailableException("The bank did not answer in time."),
            BankMode.UnknownStatus => Task.FromResult(transfer with { Status = (BankTransferStatus)99 }),
            BankMode.WrongAmount => Task.FromResult(transfer with { AmountMinor = transfer.AmountMinor + 1 }),
            _ => Task.FromResult(transfer),
        };
    }

    public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) =>
        Task.FromResult(_byReference.GetValueOrDefault(reference));

    /// <summary>Lines the bank reports that we never asked for, or with a different amount. This is how a test provokes a divergence.</summary>
    public List<BankStatementLine> Extra { get; } = [];

    /// <summary>The bank settles a transfer without anyone telling the ledger: the webhook was lost.</summary>
    public void SettleSilently(string reference) =>
        _byReference[reference] = _byReference[reference] with { Status = BankTransferStatus.Settled };

    /// <summary>References the bank forgets to list even though they settled.</summary>
    public HashSet<string> Hidden { get; } = [];

    public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct)
    {
        if (Mode == BankMode.Unavailable)
        {
            throw new BankUnavailableException("down");
        }

        if (Mode == BankMode.Garbage)
        {
            throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnreadableBody, "garbage");
        }

        var own = _byReference.Values
            .Where(t => t.Status == BankTransferStatus.Settled && !Hidden.Contains(t.Reference))
            .Select(t => new BankStatementLine(t.Reference, t.TransferId, t.AmountMinor, t.Currency, DateTimeOffset.UnixEpoch));
        return Task.FromResult<IReadOnlyList<BankStatementLine>>([.. own, .. Extra]);
    }
}

public sealed class Harness
{
    public ScriptedBank Bank { get; }

    public const string Tenant = "uk";
    public const string Ccy = "GBP";

    public static readonly DateTimeOffset Start = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    public FakeTime Time { get; }

    public IFundHoldSchedule Schedule { get; }

    public ServiceProvider Sp { get; }

    public IJournalStore Journals => Sp.GetRequiredService<IJournalStore>();

    /// <summary>
    /// A process of the Ledger. The book, the event store, the bank, the clock and the hold schedule are durable, so a test that wants a second
    /// process over the same state hands them in; the idempotency cache always starts empty.
    /// </summary>
    public Harness(
        IJournalStore? store = null, IBankingProviderRegistry? banks = null, Lab.Tenancy.TenantCatalog? tenants = null,
        InMemoryEventStore? events = null, ScriptedBank? bank = null, FakeTime? time = null, IFundHoldSchedule? schedule = null,
        IFaultPoint? faults = null)
    {
        Bank = bank ?? new ScriptedBank();
        Time = time ?? new FakeTime(Start);
        Schedule = schedule ?? new Lab.Ledger.Infrastructure.InMemoryFundHoldSchedule();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Time);
        services.AddInMemoryEventStore().AddInMemoryIdempotency();
        if (events is not null)
        {
            services.Replace(ServiceDescriptor.Singleton(events));
        }

        services.AddSingleton(store ?? new Lab.Ledger.Infrastructure.InMemoryJournalStore());
        services.AddSingleton<IBankingProvider>(Bank);
        services.AddSingleton<IOpsStore, Lab.Ledger.Infrastructure.InMemoryOpsStore>();
        if (Schedule is Lab.Ledger.Infrastructure.InMemoryFundHoldSchedule inMemorySchedule)
        {
            services.AddSingleton(inMemorySchedule);
        }

        services.AddSingleton(Schedule);
        if (banks is not null)
        {
            services.AddSingleton(banks);
        }

        if (tenants is not null)
        {
            services.AddSingleton(tenants);
        }

        if (faults is not null)
        {
            services.AddSingleton(faults);
        }

        services.AddLedgerApplication();
        Sp = services.BuildServiceProvider();
    }

    /// <summary>A new process over the same event store, book, bank, clock and hold schedule, with an empty idempotency cache, as after a crash and a restart.</summary>
    public Harness Restart(IFaultPoint? faults = null) =>
        new(Journals, events: Sp.GetRequiredService<InMemoryEventStore>(), bank: Bank, time: Time, schedule: Schedule, faults: faults);

    public Task<Result<TResult>> Send<TCommand, TResult>(TCommand command)
        where TCommand : ICommand<TResult> =>
        Sp.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);

    public async Task Fund(Guid customer, long amount, string? key = null) =>
        (await Send<FundWalletCommand, Unit>(new(Tenant, customer, Ccy, amount, key ?? Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

    public Task<long> Wallet(Guid customer) => Journals.BalanceAsync(AccountCode.Wallet(Tenant, customer, Ccy), default);

    public async Task<bool> Balanced() => (await Sp.GetRequiredService<ILedgerQueries>().TrialBalanceAsync(Tenant, default)).Balanced;
}
