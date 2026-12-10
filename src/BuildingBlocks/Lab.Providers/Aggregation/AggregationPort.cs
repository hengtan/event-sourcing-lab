namespace Lab.Providers.Aggregation;

public sealed record LinkToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>What the customer's bank connection gives back. The access token never leaves the server.</summary>
public sealed record LinkedItem(string ItemId, string AccessToken);

/// <summary>Amounts are minor units. A balance is what the bank says now, not what our ledger says.</summary>
public sealed record AggregatedAccount(string AccountId, string Name, string Mask, string Type, string Currency, long CurrentMinor, long? AvailableMinor);

/// <summary>Positive means money came into the account and negative means it left. Providers disagree on the sign, so each adapter converts to this one.</summary>
public sealed record AggregatedTransaction(string TransactionId, string AccountId, DateOnly Date, string Description, long AmountMinor, string Currency);

/// <summary>One page of changes since the cursor. Keep the cursor and send it back next time: it is what makes syncing incremental and repeatable.</summary>
public sealed record TransactionSync(IReadOnlyList<AggregatedTransaction> Added, IReadOnlyList<string> Removed, string NextCursor, bool HasMore);

/// <summary>Provider-neutral account aggregation (Open Banking). The core never sees a provider's own types.</summary>
public interface IAccountAggregator
{
    Task<LinkToken> CreateLinkTokenAsync(string tenantId, string userId, CancellationToken ct);

    /// <summary>A public token is single use. Exchanging it twice is refused.</summary>
    Task<LinkedItem> ExchangePublicTokenAsync(string publicToken, CancellationToken ct);

    Task<IReadOnlyList<AggregatedAccount>> GetAccountsAsync(string accessToken, CancellationToken ct);

    Task<TransactionSync> SyncTransactionsAsync(string accessToken, string? cursor, CancellationToken ct);
}
