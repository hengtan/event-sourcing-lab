using Lab.Application;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Ledger.Application;

public static class ServiceCollectionExtensions
{
    public const string DepositCategory = "term-deposit";
    public const string CardCategory = "card-payment";
    public const string PayoutCategory = "payout";
    public const string FundHoldCategory = "fund-hold";

    public static IServiceCollection AddLedgerApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TenantCatalog.Demo());
        services.TryAddSingleton<IFaultPoint>(NoFaultPoint.Instance);
        services.TryAddSingleton<IKeyJournals>(NoKeyJournals.Instance);
        services.TryAddSingleton(InternalReconciliationOptions.Default);
        services.TryAddScoped<IJournalCatalog>(sp => sp.GetRequiredService<IJournalStore>() as IJournalCatalog
            ?? throw new InvalidOperationException("The journal store cannot list journals by reference, so the internal reconciliation cannot run."));
        services.TryAddScoped<IStreamCatalog>(sp => sp.GetRequiredService<IEventStore>() as IStreamCatalog
            ?? throw new InvalidOperationException("The event store cannot list the streams of a category, so the internal reconciliation cannot run."));
        services.TryAddScoped<IBankingProviderRegistry>(sp => new SingleBankRegistry(sp.GetRequiredService<IBankingProvider>()));
        return services
            .AddEventSourcing(typeof(TermDeposit).Assembly)
            .AddEventSourcedAggregate<TermDeposit, Guid>(DepositCategory)
            .AddEventSourcedAggregate<CardPayment, Guid>(CardCategory)
            .AddEventSourcedAggregate<Payout, Guid>(PayoutCategory)
            .AddEventSourcedAggregate<FundHold, Guid>(FundHoldCategory)
            .AddScoped<LedgerExecutor<TermDeposit>>()
            .AddScoped<LedgerExecutor<CardPayment>>()
            .AddScoped<LedgerExecutor<Payout>>()
            .AddScoped<LedgerExecutor<FundHold>>()
            .AddScoped<KeyedEffects>()
            .AddScoped<FundHoldHandlers>()
            .AddScoped<FundHoldExpiry>()
            .AddScoped<DepositHandlers>()
            .AddScoped<CardHandlers>()
            .AddScoped<PayoutHandlers>()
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
            .AddCommandHandler<RequestPayoutCommand, Guid, PayoutHandlers>()
            .AddCommandHandler<AdvancePayoutCommand, Unit, PayoutHandlers>()
            .AddCommandHandler<ApplyBankEventCommand, Unit, PayoutHandlers>()
            .AddCommandHandler<PlaceFundHoldCommand, Guid, FundHoldHandlers>()
            .AddCommandHandler<CaptureFundHoldCommand, Unit, FundHoldHandlers>()
            .AddCommandHandler<ReleaseFundHoldCommand, Unit, FundHoldHandlers>()
            .AddScoped<OpsService>()
            .AddScoped<CardNetworkProcessor>()
            .AddSingleton<ParkedClearings>()
            .AddSingleton<ICardDirectory, InMemoryCardDirectory>()
            .AddScoped<ReconciliationService>()
            .AddScoped<InternalReconciliationService>()
            .AddScoped<DivergenceEvidenceService>()
            .AddScoped<ILedgerQueries, LedgerQueries>();
    }
}
