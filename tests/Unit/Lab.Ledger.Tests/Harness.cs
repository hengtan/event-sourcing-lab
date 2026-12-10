using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class Harness
{
    public const string Tenant = "uk";
    public const string Ccy = "GBP";

    public FakeTime Time { get; } = new(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));

    public ServiceProvider Sp { get; }

    public IJournalStore Journals => Sp.GetRequiredService<IJournalStore>();

    public Harness(IJournalStore? store = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Time);
        services.AddInMemoryEventStore().AddInMemoryIdempotency();
        services.AddSingleton(store ?? new Lab.Ledger.Infrastructure.InMemoryJournalStore());
        services.AddLedgerApplication();
        Sp = services.BuildServiceProvider();
    }

    public Task<Result<TResult>> Send<TCommand, TResult>(TCommand command)
        where TCommand : ICommand<TResult> =>
        Sp.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);

    public async Task Fund(Guid customer, long amount, string? key = null) =>
        (await Send<FundWalletCommand, Unit>(new(Tenant, customer, Ccy, amount, key ?? Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

    public Task<long> Wallet(Guid customer) => Journals.BalanceAsync(AccountCode.Wallet(Tenant, customer, Ccy), default);

    public async Task<bool> Balanced() => (await Sp.GetRequiredService<ILedgerQueries>().TrialBalanceAsync(Tenant, default)).Balanced;
}
