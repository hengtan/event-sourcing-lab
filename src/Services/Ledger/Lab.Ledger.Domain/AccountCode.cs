namespace Lab.Ledger.Domain;

public enum AccountKind
{
    Wallet,
    Hold,
    TermDeposit,
    Merchant,
    RewardFunding,
    Clearing,
    Receivable,
    Suspense,
}

/// <summary>
/// Accounts are named tenant:kind:owner:currency. The tenant is in the name, so two banks can never touch the same account,
/// and a posting for a different tenant or currency than its journal is rejected before it is written.
/// </summary>
public static class AccountCode
{
    private static readonly Dictionary<AccountKind, string> Names = new()
    {
        [AccountKind.Wallet] = "wallet",
        [AccountKind.Hold] = "hold",
        [AccountKind.TermDeposit] = "deposit",
        [AccountKind.Merchant] = "merchant",
        [AccountKind.RewardFunding] = "reward",
        [AccountKind.Clearing] = "clearing",
        [AccountKind.Receivable] = "receivable",
        [AccountKind.Suspense] = "suspense",
    };

    public static string Of(string tenantId, AccountKind kind, string owner, string currency) =>
        $"{tenantId}:{Names[kind]}:{owner}:{currency}";

    public static string Wallet(string tenantId, Guid customer, string currency) => Of(tenantId, AccountKind.Wallet, customer.ToString("N"), currency);

    public static string Hold(string tenantId, Guid customer, string currency) => Of(tenantId, AccountKind.Hold, customer.ToString("N"), currency);

    public static string TermDeposit(string tenantId, Guid customer, string currency) => Of(tenantId, AccountKind.TermDeposit, customer.ToString("N"), currency);

    public static string Merchant(string tenantId, string merchant, string currency) => Of(tenantId, AccountKind.Merchant, merchant, currency);

    public static string RewardFunding(string tenantId, string merchant, string currency) => Of(tenantId, AccountKind.RewardFunding, merchant, currency);

    public static string Clearing(string tenantId, string currency) => Of(tenantId, AccountKind.Clearing, "bank", currency);

    /// <summary>What the bank is owed by customers who could not cover a card clearing the network forced it to pay. It goes negative, because a debit here is money owed to the bank.</summary>
    public static string CardReceivable(string tenantId, string currency) => Of(tenantId, AccountKind.Receivable, "cards", currency);

    /// <summary>
    /// Money the book showed without a source, or lost without a destination, after someone changed a line from outside the service. Only the
    /// owner's correct-journal posts here, taking the difference off the account the line was changed on, so the customer's balance is right
    /// again and the amount stays visible until someone decides where it goes. It goes negative when the edit took money away.
    /// </summary>
    public static string Suspense(string tenantId, string currency) => Of(tenantId, AccountKind.Suspense, "incidents", currency);

    public static bool IsValid(string account, string tenantId, string currency)
    {
        var parts = account.Split(':');
        return parts.Length == 4 && parts[0] == tenantId && parts[3] == currency && Names.ContainsValue(parts[1]) && parts[2].Length > 0;
    }

    /// <summary>Wallets, holds, deposits and merchant balances are money owed to someone and can never go below zero.</summary>
    public static bool MustStayNonNegative(string account) =>
        account.Split(':') is [_, "wallet" or "hold" or "deposit" or "merchant", _, _];
}
