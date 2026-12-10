namespace Lab.CardNetwork;

public sealed record NetworkAuthorization(string NetworkRef, string CardToken, long AmountMinor, string Currency, string Merchant);

public sealed record NetworkReversal(string NetworkRef);

public sealed record NetworkClearing(string ClearingId, string NetworkRef, long AmountMinor, string Currency);

public sealed record SettlementLine(string NetworkRef, long AmountMinor);

public sealed record NetworkSettlementBatch(string BatchId, IReadOnlyList<SettlementLine> Lines, long TotalMinor);
