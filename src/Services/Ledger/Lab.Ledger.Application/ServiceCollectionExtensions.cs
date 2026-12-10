using Lab.Application;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Application;

public static class ServiceCollectionExtensions
{
    public const string DepositCategory = "term-deposit";
    public const string CardCategory = "card-payment";

    public static IServiceCollection AddLedgerApplication(this IServiceCollection services) =>
        services
            .AddEventSourcing(typeof(TermDeposit).Assembly)
            .AddEventSourcedAggregate<TermDeposit, Guid>(DepositCategory)
            .AddEventSourcedAggregate<CardPayment, Guid>(CardCategory)
            .AddScoped<LedgerExecutor<TermDeposit>>()
            .AddScoped<LedgerExecutor<CardPayment>>()
            .AddScoped<DepositHandlers>()
            .AddScoped<CardHandlers>()
            .AddCommandHandler<FundWalletCommand, Unit, FundWalletHandler>()
            .AddCommandHandler<OpenDepositCommand, Guid, DepositHandlers>()
            .AddCommandHandler<AdvanceDepositCommand, Unit, DepositHandlers>()
            .AddCommandHandler<RedeemDepositCommand, Unit, DepositHandlers>()
            .AddCommandHandler<CancelDepositCommand, Unit, DepositHandlers>()
            .AddCommandHandler<AuthorizeCardCommand, Guid, CardHandlers>()
            .AddCommandHandler<CaptureCardCommand, Unit, CardHandlers>()
            .AddCommandHandler<SettleCardCommand, Unit, CardHandlers>()
            .AddCommandHandler<ReverseCardCommand, Unit, CardHandlers>()
            .AddCommandHandler<RefundCardCommand, Unit, CardHandlers>()
            .AddScoped<ILedgerQueries, LedgerQueries>();
}
