using Lab.Application;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

public sealed record FundWalletCommand(string TenantId, Guid CustomerId, string Currency, long AmountMinor, string IdempotencyKey)
    : ICommand<Unit>, IIdempotentCommand;

public sealed record OpenDepositCommand(
    string TenantId, Guid CustomerId, string Currency, long PrincipalMinor, int TermDays, int RewardBasisPoints, string Merchant, string IdempotencyKey)
    : ICommand<Guid>, IIdempotentCommand;

public sealed record AdvanceDepositCommand(Guid DepositId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record RedeemDepositCommand(Guid DepositId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record CancelDepositCommand(Guid DepositId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record AuthorizeCardCommand(string TenantId, Guid CustomerId, string Currency, long AmountMinor, string Merchant, string IdempotencyKey)
    : ICommand<Guid>, IIdempotentCommand;

public sealed record CaptureCardCommand(Guid PaymentId, long AmountMinor, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record SettleCardCommand(Guid PaymentId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record ReverseCardCommand(Guid PaymentId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record RefundCardCommand(Guid PaymentId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;
