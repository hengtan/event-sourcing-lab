namespace Lab.Ledger.Contracts;

public sealed record FundWalletRequest(Guid CustomerId, string Currency, long AmountMinor);

public sealed record WalletResponse(Guid CustomerId, string Currency, long BalanceMinor, long HeldMinor, long DepositedMinor, string TenantId);

public sealed record OpenDepositRequest(Guid CustomerId, string Currency, long PrincipalMinor, int TermDays, int RewardBasisPoints, string Merchant);

public sealed record DepositResponse(
    Guid DepositId, Guid CustomerId, string TenantId, string Currency, long PrincipalMinor, long RewardMinor, int TermDays, int RewardBasisPoints,
    string Merchant, string Status, DateTimeOffset? MaturesAt);

public sealed record AuthorizeCardRequest(Guid CustomerId, string Currency, long AmountMinor, string Merchant);

public sealed record CaptureCardRequest(long AmountMinor);

public sealed record CardPaymentResponse(
    Guid PaymentId, Guid CustomerId, string TenantId, string Currency, long AuthorizedMinor, long CapturedMinor, string Merchant, string Status);

public sealed record PostingResponse(string Account, long AmountMinor);

public sealed record JournalResponse(Guid JournalId, string Reference, string Memo, DateTimeOffset At, string Currency, IReadOnlyList<PostingResponse> Postings);

public sealed record JournalsResponse(string Account, long BalanceMinor, IReadOnlyList<JournalResponse> Journals);

public sealed record TrialBalanceResponse(string TenantId, bool Balanced, long SumMinor, IReadOnlyDictionary<string, long> Balances);

public sealed record RequestPayoutRequest(Guid CustomerId, string Currency, long AmountMinor, string Destination);

public sealed record PayoutResponse(
    Guid PayoutId, Guid CustomerId, string TenantId, string Currency, long AmountMinor, string Destination, string Status, string? TransferId, string? FailureReason);
