using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

/// <summary>Every posting the products can make, in one place, so the double entry of each business step can be read and tested without any I/O.</summary>
public static class Books
{
    public static Result<Journal> FundWallet(string reference, string tenant, Guid customer, string currency, long amount, DateTimeOffset now) =>
        Journal.Create(reference, tenant, currency, "Funds received from the bank", now,
            [new(AccountCode.Wallet(tenant, customer, currency), amount), new(AccountCode.Clearing(tenant, currency), -amount)]);

    public static string DepositFundReference(Guid depositId) => $"deposit:{depositId}:fund";

    public static Result<Journal> LockPrincipal(TermDeposit d, DateTimeOffset now) =>
        Journal.Create(DepositFundReference(d.Id), d.TenantId, d.Currency, "Principal locked in a term deposit", now,
            [new(AccountCode.Wallet(d.TenantId, d.CustomerId, d.Currency), -d.Principal), new(AccountCode.TermDeposit(d.TenantId, d.CustomerId, d.Currency), d.Principal)]);

    public static Result<Journal?> PayReward(TermDeposit d, DateTimeOffset now)
    {
        var reward = TermDeposit.RewardFor(d.Principal, d.RewardBasisPoints);
        if (reward == 0)
        {
            return (Journal?)null;
        }

        var journal = Journal.Create(DepositOutcomeReference(d.Id), d.TenantId, d.Currency, $"Upfront reward paid by {d.Merchant}", now,
            [new(AccountCode.RewardFunding(d.TenantId, d.Merchant, d.Currency), -reward), new(AccountCode.Wallet(d.TenantId, d.CustomerId, d.Currency), reward)]);
        return journal.IsFailure ? journal.Error : journal.Value;
    }

    public static string DepositReleaseReference(Guid depositId) => $"deposit:{depositId}:release";

    /// <summary>
    /// A funded deposit ends its funding in one of two ways: activated, with the reward paid, or cancelled, with the principal refunded.
    /// Both book under this one reference, so when they race the book takes the first and refuses the other, the way capture and reverse
    /// share the close of a card payment. A cancelled deposit returns a principal locked behind its back under it too.
    /// </summary>
    public static string DepositOutcomeReference(Guid depositId) => $"deposit:{depositId}:outcome";

    /// <summary>The references the reward and the refund used before they shared one. An outcome booked under one of them before the change still counts.</summary>
    public static IReadOnlyList<string> LegacyDepositOutcomeReferences(Guid depositId) => [$"deposit:{depositId}:reward", $"deposit:{depositId}:refund"];

    /// <summary>Whether an outcome in the book paid the reward, which is what tells an activation from a refund.</summary>
    public static bool PaidReward(Journal outcome, TermDeposit d) =>
        outcome.Postings.Any(p => p.Account == AccountCode.RewardFunding(d.TenantId, d.Merchant, d.Currency) && p.Amount < 0);

    public static Result<Journal> ReleasePrincipal(TermDeposit d, bool early, DateTimeOffset now)
    {
        var clawback = early ? d.Reward : 0;
        var postings = new List<Posting>
        {
            new(AccountCode.TermDeposit(d.TenantId, d.CustomerId, d.Currency), -d.Principal),
            new(AccountCode.Wallet(d.TenantId, d.CustomerId, d.Currency), d.Principal - clawback),
        };
        if (clawback > 0)
        {
            postings.Add(new(AccountCode.RewardFunding(d.TenantId, d.Merchant, d.Currency), clawback));
        }

        return Journal.Create(DepositReleaseReference(d.Id), d.TenantId, d.Currency, early ? "Early redemption, reward taken back" : "Term deposit redeemed", now, postings);
    }

    /// <summary>
    /// Whether a release already in the book took the reward back. With a reward the clawback line says it; with nothing to take back the
    /// lines are the same either way, and the time the book records decides.
    /// </summary>
    public static bool ReleasedEarly(Journal release, TermDeposit d) =>
        d.Reward > 0
            ? release.Postings.Any(p => p.Account == AccountCode.RewardFunding(d.TenantId, d.Merchant, d.Currency) && p.Amount > 0)
            : !d.IsMature(release.At);

    public static Result<Journal> RefundPrincipal(TermDeposit d, DateTimeOffset now) =>
        Journal.Create(DepositOutcomeReference(d.Id), d.TenantId, d.Currency, "Funded deposit cancelled", now,
            [new(AccountCode.TermDeposit(d.TenantId, d.CustomerId, d.Currency), -d.Principal), new(AccountCode.Wallet(d.TenantId, d.CustomerId, d.Currency), d.Principal)]);

    /// <summary>Capture and reverse of a card payment both book under this one reference, so the book takes the first and refuses the other: only one of them can ever release the authorization.</summary>
    public static string CardCloseReference(Guid paymentId) => $"card:{paymentId}:close";

    /// <summary>The references capture and reverse used before they shared one. A payment closed under one of them before the change still counts as closed.</summary>
    public static IReadOnlyList<string> LegacyCardCloseReferences(Guid paymentId) => [$"card:{paymentId}:capture", $"card:{paymentId}:reverse"];

    public static string CardAuthorizeReference(Guid paymentId) => $"card:{paymentId}:authorize";

    public static string CardSettleReference(Guid paymentId) => $"card:{paymentId}:settle";

    public static string CardRefundReference(Guid paymentId) => $"card:{paymentId}:refund";

    /// <summary>What a card close in the book says was captured: the merchant line, or zero for a reversal.</summary>
    public static long CapturedBy(Journal close, CardPayment c) =>
        close.Postings.Where(p => p.Account == AccountCode.Merchant(c.TenantId, c.Merchant, c.Currency)).Sum(p => p.Amount);

    public static Result<Journal> Hold(CardPayment c, DateTimeOffset now) =>
        Journal.Create(CardAuthorizeReference(c.Id), c.TenantId, c.Currency, $"Card authorization at {c.Merchant}", now,
            [new(AccountCode.Wallet(c.TenantId, c.CustomerId, c.Currency), -c.Authorized), new(AccountCode.Hold(c.TenantId, c.CustomerId, c.Currency), c.Authorized)]);

    /// <summary>
    /// A capture below the authorization frees the rest. A capture above it (a tip, a fuel pump) takes the extra from the wallet, and whatever
    /// the wallet cannot cover is booked as owed to the bank, because the network obliges the issuer to pay the merchant either way.
    /// </summary>
    public static Result<Journal> Capture(CardPayment c, long captured, long walletAvailable, DateTimeOffset now)
    {
        var postings = new List<Posting>
        {
            new(AccountCode.Hold(c.TenantId, c.CustomerId, c.Currency), -c.Authorized),
            new(AccountCode.Merchant(c.TenantId, c.Merchant, c.Currency), captured),
        };
        if (c.Authorized > captured)
        {
            postings.Add(new(AccountCode.Wallet(c.TenantId, c.CustomerId, c.Currency), c.Authorized - captured));
        }
        else if (captured > c.Authorized)
        {
            var extra = captured - c.Authorized;
            var fromWallet = Math.Min(extra, Math.Max(walletAvailable, 0));
            if (fromWallet > 0)
            {
                postings.Add(new(AccountCode.Wallet(c.TenantId, c.CustomerId, c.Currency), -fromWallet));
            }

            if (extra > fromWallet)
            {
                postings.Add(new(AccountCode.CardReceivable(c.TenantId, c.Currency), -(extra - fromWallet)));
            }
        }

        return Journal.Create(CardCloseReference(c.Id), c.TenantId, c.Currency, $"Card capture at {c.Merchant}", now, postings);
    }

    public static Result<Journal> Settle(CardPayment c, DateTimeOffset now) =>
        Journal.Create(CardSettleReference(c.Id), c.TenantId, c.Currency, $"Settlement to {c.Merchant}", now,
            [new(AccountCode.Merchant(c.TenantId, c.Merchant, c.Currency), -c.Captured), new(AccountCode.Clearing(c.TenantId, c.Currency), c.Captured)]);

    public static Result<Journal> Release(CardPayment c, DateTimeOffset now) =>
        Journal.Create(CardCloseReference(c.Id), c.TenantId, c.Currency, $"Authorization at {c.Merchant} reversed", now,
            [new(AccountCode.Hold(c.TenantId, c.CustomerId, c.Currency), -c.Authorized), new(AccountCode.Wallet(c.TenantId, c.CustomerId, c.Currency), c.Authorized)]);

    public static Result<Journal> Refund(CardPayment c, DateTimeOffset now) =>
        Journal.Create(CardRefundReference(c.Id), c.TenantId, c.Currency, $"Refund from {c.Merchant}", now,
            [new(AccountCode.Merchant(c.TenantId, c.Merchant, c.Currency), -c.Captured), new(AccountCode.Wallet(c.TenantId, c.CustomerId, c.Currency), c.Captured)]);

    public static string PlaceReference(Guid holdId) => $"fund-hold:{holdId}:place";

    /// <summary>Capture, release and expiry of a hold all book under this one reference. The book takes the first and refuses any other lines, so only one of them can ever move the money.</summary>
    public static string CloseReference(Guid holdId) => $"fund-hold:{holdId}:close";

    public static Result<Journal> PlaceHold(FundHold h, DateTimeOffset now) =>
        Journal.Create(PlaceReference(h.Id), h.TenantId, h.Currency, $"Funds held for {h.Merchant}", now,
            [new(AccountCode.Wallet(h.TenantId, h.CustomerId, h.Currency), -h.Amount), new(AccountCode.Hold(h.TenantId, h.CustomerId, h.Currency), h.Amount)]);

    public static Result<Journal> CaptureHold(FundHold h, long captured, DateTimeOffset now)
    {
        var postings = new List<Posting>
        {
            new(AccountCode.Hold(h.TenantId, h.CustomerId, h.Currency), -h.Amount),
            new(AccountCode.Merchant(h.TenantId, h.Merchant, h.Currency), captured),
        };
        if (h.Amount > captured)
        {
            postings.Add(new(AccountCode.Wallet(h.TenantId, h.CustomerId, h.Currency), h.Amount - captured));
        }

        return Journal.Create(CloseReference(h.Id), h.TenantId, h.Currency, $"Hold captured by {h.Merchant}", now, postings);
    }

    public static Result<Journal> ReturnHold(FundHold h, bool expired, DateTimeOffset now) =>
        Journal.Create(CloseReference(h.Id), h.TenantId, h.Currency, expired ? $"Hold for {h.Merchant} expired" : $"Hold for {h.Merchant} released", now,
            [new(AccountCode.Hold(h.TenantId, h.CustomerId, h.Currency), -h.Amount), new(AccountCode.Wallet(h.TenantId, h.CustomerId, h.Currency), h.Amount)]);

    /// <summary>What a close journal already in the book says was captured: the merchant line, or zero for a release or an expiry.</summary>
    public static long CapturedBy(Journal close, FundHold h) =>
        close.Postings.Where(p => p.Account == AccountCode.Merchant(h.TenantId, h.Merchant, h.Currency)).Sum(p => p.Amount);

    public static Result<Journal> HoldPayout(Payout p, DateTimeOffset now) =>
        Journal.Create($"payout:{p.Id}:request", p.TenantId, p.Currency, $"Payout requested to {p.Destination}", now,
            [new(AccountCode.Wallet(p.TenantId, p.CustomerId, p.Currency), -p.Amount), new(AccountCode.Hold(p.TenantId, p.CustomerId, p.Currency), p.Amount)]);

    public static Result<Journal> SettlePayout(Payout p, DateTimeOffset now) =>
        Journal.Create($"payout:{p.Id}:settle", p.TenantId, p.Currency, "Payout settled by the bank", now,
            [new(AccountCode.Hold(p.TenantId, p.CustomerId, p.Currency), -p.Amount), new(AccountCode.Clearing(p.TenantId, p.Currency), p.Amount)]);

    public static Result<Journal> ReleasePayout(Payout p, DateTimeOffset now) =>
        Journal.Create($"payout:{p.Id}:fail", p.TenantId, p.Currency, "Payout failed, money returned", now,
            [new(AccountCode.Hold(p.TenantId, p.CustomerId, p.Currency), -p.Amount), new(AccountCode.Wallet(p.TenantId, p.CustomerId, p.Currency), p.Amount)]);
}
