using Lab.EventSourcing;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;

namespace Lab.Ledger.Application;

public interface ILedgerQueries
{
    Task<WalletResponse> WalletAsync(string tenantId, Guid customerId, string currency, CancellationToken ct);

    Task<JournalsResponse> StatementAsync(string account, CancellationToken ct);

    Task<TrialBalanceResponse> TrialBalanceAsync(string tenantId, CancellationToken ct);

    Task<DepositResponse?> DepositAsync(Guid id, CancellationToken ct);

    Task<CardPaymentResponse?> CardAsync(Guid id, CancellationToken ct);

    Task<PayoutResponse?> PayoutAsync(Guid id, CancellationToken ct);

    Task<FundHoldResponse?> FundHoldAsync(Guid id, CancellationToken ct);
}

public sealed class LedgerQueries(
    IJournalStore journals, IAggregateRepository<TermDeposit, Guid> deposits, IAggregateRepository<CardPayment, Guid> cards, IAggregateRepository<Payout, Guid> payouts,
    IAggregateRepository<FundHold, Guid> holds)
    : ILedgerQueries
{
    public Task<WalletResponse> WalletAsync(string tenantId, Guid customerId, string currency, CancellationToken ct) =>
        BookReads.WalletAsync(journals, tenantId, customerId, currency, ct);

    public Task<JournalsResponse> StatementAsync(string account, CancellationToken ct) =>
        BookReads.StatementAsync(journals, account, ct);

    public async Task<TrialBalanceResponse> TrialBalanceAsync(string tenantId, CancellationToken ct)
    {
        var balances = await journals.BalancesAsync(tenantId, ct);
        var sum = balances.Values.Aggregate(Int128.Zero, (total, balance) => total + balance);
        return new TrialBalanceResponse(tenantId, sum == 0, (long)Int128.Clamp(sum, long.MinValue, long.MaxValue), balances);
    }

    public async Task<DepositResponse?> DepositAsync(Guid id, CancellationToken ct) =>
        await deposits.LoadAsync(id, ct) is { } d
            ? new DepositResponse(d.Id, d.CustomerId, d.TenantId, d.Currency, d.Principal, d.Reward, d.TermDays, d.RewardBasisPoints, d.Merchant, d.Status.ToString(), d.MaturesAt)
            : null;

    public async Task<CardPaymentResponse?> CardAsync(Guid id, CancellationToken ct) =>
        await cards.LoadAsync(id, ct) is { } c
            ? new CardPaymentResponse(c.Id, c.CustomerId, c.TenantId, c.Currency, c.Authorized, c.Captured, c.Merchant, c.Status.ToString())
            : null;

    public async Task<PayoutResponse?> PayoutAsync(Guid id, CancellationToken ct) =>
        await payouts.LoadAsync(id, ct) is { } p
            ? new PayoutResponse(p.Id, p.CustomerId, p.TenantId, p.Currency, p.Amount, p.Destination, p.Status.ToString(), p.TransferId, p.FailureReason)
            : null;

    public async Task<FundHoldResponse?> FundHoldAsync(Guid id, CancellationToken ct) =>
        await holds.LoadAsync(id, ct) is { } h
            ? new FundHoldResponse(h.Id, h.CustomerId, h.TenantId, h.Currency, h.Amount, h.Captured, h.Released, h.Merchant, h.Status.ToString(), h.PlacedAt, h.ExpiresAt)
            : null;
}

/// <summary>The wallet and statement reads, against whichever copy of the book the caller hands in: the primary or a replica.</summary>
public static class BookReads
{
    public static async Task<WalletResponse> WalletAsync(IJournalStore journals, string tenantId, Guid customerId, string currency, CancellationToken ct)
    {
        var ccy = currency.ToUpperInvariant();
        return new WalletResponse(
            customerId, ccy,
            await journals.BalanceAsync(AccountCode.Wallet(tenantId, customerId, ccy), ct),
            await journals.BalanceAsync(AccountCode.Hold(tenantId, customerId, ccy), ct),
            await journals.BalanceAsync(AccountCode.TermDeposit(tenantId, customerId, ccy), ct),
            tenantId);
    }

    public static async Task<JournalsResponse> StatementAsync(IJournalStore journals, string account, CancellationToken ct)
    {
        var list = await journals.JournalsAsync(account, ct);
        return new JournalsResponse(
            account,
            await journals.BalanceAsync(account, ct),
            list.Select(j => new JournalResponse(j.Id, j.Reference, j.Memo, j.At, j.Currency, j.Postings.Select(p => new PostingResponse(p.Account, p.Amount)).ToList())).ToList());
    }
}
