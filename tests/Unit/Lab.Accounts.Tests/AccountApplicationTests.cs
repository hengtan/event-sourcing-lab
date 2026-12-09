using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.Tests;

public class AccountApplicationTests
{
    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryEventStore().AddInMemoryIdempotency().AddAccountsApplication();
        return services.BuildServiceProvider();
    }

    private static async Task<(ServiceProvider Sp, Guid Id)> OpenWith(decimal balance)
    {
        var sp = Build();
        var open = sp.GetRequiredService<ICommandHandler<OpenAccountCommand, Guid>>();
        var id = (await open.HandleAsync(new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()), default)).Value;
        if (balance > 0)
        {
            var deposit = sp.GetRequiredService<ICommandHandler<DepositCommand, Unit>>();
            await deposit.HandleAsync(new DepositCommand(id, balance, Guid.NewGuid().ToString()), default);
        }

        return (sp, id);
    }

    private static async Task<decimal> BalanceOf(ServiceProvider sp, Guid id) =>
        (await sp.GetRequiredService<IAggregateRepository<Account, Guid>>().LoadAsync(id, default))!.Balance;

    [Fact]
    public async Task Opening_with_the_same_idempotency_key_returns_the_same_account()
    {
        var sp = Build();
        var open = sp.GetRequiredService<ICommandHandler<OpenAccountCommand, Guid>>();
        var holder = Guid.NewGuid();

        var first = await open.HandleAsync(new OpenAccountCommand(holder, "BRL", "key-1"), default);
        var second = await open.HandleAsync(new OpenAccountCommand(holder, "BRL", "key-1"), default);

        second.Value.ShouldBe(first.Value);
    }

    [Fact]
    public async Task Retrying_a_deposit_with_the_same_key_credits_once()
    {
        var (sp, id) = await OpenWith(0);
        var deposit = sp.GetRequiredService<ICommandHandler<DepositCommand, Unit>>();

        await deposit.HandleAsync(new DepositCommand(id, 100m, "same-key"), default);
        await deposit.HandleAsync(new DepositCommand(id, 100m, "same-key"), default);

        (await BalanceOf(sp, id)).ShouldBe(100m);
    }

    [Fact]
    public async Task Concurrent_withdrawals_never_overdraw_the_account()
    {
        var (sp, id) = await OpenWith(100m);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var scope = sp.CreateScope();
            var withdraw = scope.ServiceProvider.GetRequiredService<ICommandHandler<WithdrawCommand, Unit>>();
            return await withdraw.HandleAsync(new WithdrawCommand(id, 30m, Guid.NewGuid().ToString()), default);
        }));

        results.Count(r => r.IsSuccess).ShouldBe(3);
        results.Single(r => r.IsFailure).Error.Code.ShouldBe(AccountErrors.InsufficientFunds.Code);
        (await BalanceOf(sp, id)).ShouldBe(10m);
    }

    [Fact]
    public async Task Withdrawing_from_an_unknown_account_is_not_found()
    {
        var sp = Build();
        var withdraw = sp.GetRequiredService<ICommandHandler<WithdrawCommand, Unit>>();

        var result = await withdraw.HandleAsync(new WithdrawCommand(Guid.NewGuid(), 1m, "k"), default);

        result.Error.Type.ShouldBe(ErrorType.NotFound);
    }

    [Fact]
    public async Task Transfer_out_is_idempotent_by_reference()
    {
        var (sp, id) = await OpenWith(500m);
        var transfer = sp.GetRequiredService<ICommandHandler<TransferOutCommand, Unit>>();
        var cmd = new TransferOutCommand(id, Guid.NewGuid(), 200m, "saga-1:debit");

        await transfer.HandleAsync(cmd, default);
        await transfer.HandleAsync(cmd, default);

        (await BalanceOf(sp, id)).ShouldBe(300m);
    }
}
