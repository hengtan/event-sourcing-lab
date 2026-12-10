namespace Lab.Providers.Aggregation;

/// <summary>
/// An aggregator shaped like Plaid: link token, single-use public token, access token, accounts and a cursor-based transaction sync.
/// The data is fixed so tests can assert it, and <see cref="AddTransaction"/> lets a test make the bank move after the first sync.
/// </summary>
public sealed class FakeAggregator(TimeProvider time, int pageSize = 3) : IAccountAggregator
{
    private readonly object _gate = new();
    private readonly HashSet<string> _openPublicTokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
    private readonly List<AggregatedTransaction> _transactions =
    [
        Tx("txn_001", "acc_checking", "2026-12-01", "Salary ACME Ltd", 320_000),
        Tx("txn_002", "acc_checking", "2026-12-02", "Rent", -120_000),
        Tx("txn_003", "acc_checking", "2026-12-03", "Grocery store", -4_599),
        Tx("txn_004", "acc_checking", "2026-12-05", "Coffee", -380),
        Tx("txn_005", "acc_savings", "2026-12-06", "Transfer from checking", 50_000),
    ];

    private int _sequence;

    private static AggregatedTransaction Tx(string id, string account, string date, string text, long minor) =>
        new(id, account, DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), text, minor, "GBP");

    /// <summary>Stands in for the customer finishing the bank's login screen: it is how a public token comes to exist.</summary>
    public string NewPublicToken()
    {
        lock (_gate)
        {
            var token = $"public-sandbox-{++_sequence:D4}";
            _openPublicTokens.Add(token);
            return token;
        }
    }

    public void AddTransaction(AggregatedTransaction transaction)
    {
        lock (_gate)
        {
            _transactions.Add(transaction);
        }
    }

    public Task<LinkToken> CreateLinkTokenAsync(string tenantId, string userId, CancellationToken ct) =>
        Task.FromResult(new LinkToken($"link-sandbox-{tenantId}-{userId}", time.GetUtcNow().AddHours(4)));

    public Task<LinkedItem> ExchangePublicTokenAsync(string publicToken, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_openPublicTokens.Remove(publicToken))
            {
                throw new ProviderRejectedException("INVALID_PUBLIC_TOKEN", "The public token is unknown or was already exchanged.");
            }

            var item = new LinkedItem($"item_{++_sequence:D4}", $"access-sandbox-{_sequence:D4}");
            _items[item.AccessToken] = item.ItemId;
            return Task.FromResult(item);
        }
    }

    public Task<IReadOnlyList<AggregatedAccount>> GetAccountsAsync(string accessToken, CancellationToken ct)
    {
        lock (_gate)
        {
            Require(accessToken);
            IReadOnlyList<AggregatedAccount> accounts =
            [
                new("acc_checking", "Plaid Checking", "0000", "depository", "GBP", Balance("acc_checking", 100_000), Balance("acc_checking", 100_000) - 2_000),
                new("acc_savings", "Plaid Saving", "1111", "depository", "GBP", Balance("acc_savings", 400_000), Balance("acc_savings", 400_000)),
            ];
            return Task.FromResult(accounts);
        }
    }

    public Task<TransactionSync> SyncTransactionsAsync(string accessToken, string? cursor, CancellationToken ct)
    {
        lock (_gate)
        {
            Require(accessToken);
            var from = cursor is null ? 0 : ParseCursor(cursor);
            var page = _transactions.Skip(from).Take(pageSize).ToList();
            var next = from + page.Count;
            return Task.FromResult(new TransactionSync(page, [], $"cursor-{next}", next < _transactions.Count));
        }
    }

    private long Balance(string account, long opening) => opening + _transactions.Where(t => t.AccountId == account).Sum(t => t.AmountMinor);

    private void Require(string accessToken)
    {
        if (!_items.ContainsKey(accessToken))
        {
            throw new ProviderRejectedException("INVALID_ACCESS_TOKEN", "The access token is unknown.");
        }
    }

    private static int ParseCursor(string cursor) =>
        cursor.StartsWith("cursor-", StringComparison.Ordinal) && int.TryParse(cursor.AsSpan(7), out var index) && index >= 0
            ? index
            : throw new ProviderRejectedException("INVALID_CURSOR", "The cursor was not issued by this provider.");
}
