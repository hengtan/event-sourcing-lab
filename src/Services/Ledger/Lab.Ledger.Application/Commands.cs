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

public sealed record AuthorizeCardCommand(string TenantId, Guid CustomerId, string Currency, long AmountMinor, string Merchant, string IdempotencyKey, Guid? PaymentId = null)
    : ICommand<Guid>, IIdempotentCommand;

public sealed record CaptureCardCommand(Guid PaymentId, long AmountMinor, string IdempotencyKey, int OverCaptureBasisPoints = 0) : ICommand<Unit>, IIdempotentCommand;

public sealed record SettleCardCommand(Guid PaymentId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record ReverseCardCommand(Guid PaymentId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record RefundCardCommand(Guid PaymentId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record RequestPayoutCommand(string TenantId, Guid CustomerId, string Currency, long AmountMinor, string Destination, string IdempotencyKey)
    : ICommand<Guid>, IIdempotentCommand;

public sealed record AdvancePayoutCommand(Guid PayoutId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

/// <summary>
/// A webhook from the bank. The provider's event id is the idempotency key, so the same event twice is applied once.
/// When <paramref name="Provider"/> is set, the event only applies to a payout whose tenant is routed to that provider.
/// </summary>
public sealed record ApplyBankEventCommand(string Type, string Reference, string TransferId, long AmountMinor, string Currency, string IdempotencyKey, string? Provider = null)
    : ICommand<Unit>, IIdempotentCommand;
