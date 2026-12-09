using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.Application;

public static class ServiceCollectionExtensions
{
    public const string StreamCategory = "account";

    public static IServiceCollection AddAccountsApplication(this IServiceCollection services) =>
        services
            .AddEventSourcing(typeof(Account).Assembly)
            .AddEventSourcedAggregate<Account, Guid>(StreamCategory)
            .AddCommandHandler<OpenAccountCommand, Guid, OpenAccountHandler>()
            .AddCommandHandler<DepositCommand, Unit, DepositHandler>()
            .AddCommandHandler<WithdrawCommand, Unit, WithdrawHandler>()
            .AddCommandHandler<TransferOutCommand, Unit, TransferOutHandler>();
}
