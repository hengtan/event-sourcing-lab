using Lab.Application;

namespace Lab.Accounts.Application;

public sealed record OpenAccountCommand(Guid HolderId, string Currency, string IdempotencyKey, string TenantId = "default")
    : ICommand<Guid>, IIdempotentCommand;

public sealed record DepositCommand(Guid AccountId, decimal Amount, string IdempotencyKey, string? Reference = null, Guid? CounterpartyAccountId = null)
    : ICommand<Lab.SharedKernel.Unit>, IIdempotentCommand;

public sealed record WithdrawCommand(Guid AccountId, decimal Amount, string IdempotencyKey, string? Reference = null)
    : ICommand<Lab.SharedKernel.Unit>, IIdempotentCommand;

public sealed record AuthorizeCardPurchaseCommand(Guid AccountId, decimal Amount, string Merchant, string IdempotencyKey, string? Reference = null)
    : ICommand<Lab.SharedKernel.Unit>, IIdempotentCommand;

public sealed record TransferOutCommand(Guid AccountId, Guid DestinationAccountId, decimal Amount, string Reference)
    : ICommand<Lab.SharedKernel.Unit>, IIdempotentCommand
{
    public string IdempotencyKey => Reference;
}
