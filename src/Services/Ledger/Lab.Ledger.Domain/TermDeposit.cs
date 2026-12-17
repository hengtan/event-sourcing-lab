using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Ledger.Domain;

public enum TermDepositStatus
{
    Opened,
    Funded,
    Active,
    Matured,
    Redeemed,
    Cancelled,
}

[EventType("deposit.opened.v1")]
public sealed record TermDepositOpened(
    Guid EventId, DateTimeOffset OccurredAt, Guid DepositId, Guid CustomerId, string TenantId, string Currency,
    long Principal, int TermDays, int RewardBasisPoints, string Merchant)
    : DomainEvent(EventId, OccurredAt);

[EventType("deposit.funded.v1")]
public sealed record TermDepositFunded(Guid EventId, DateTimeOffset OccurredAt) : DomainEvent(EventId, OccurredAt);

[EventType("deposit.activated.v1")]
public sealed record TermDepositActivated(Guid EventId, DateTimeOffset OccurredAt, long Reward, DateTimeOffset MaturesAt)
    : DomainEvent(EventId, OccurredAt);

[EventType("deposit.matured.v1")]
public sealed record TermDepositMatured(Guid EventId, DateTimeOffset OccurredAt) : DomainEvent(EventId, OccurredAt);

[EventType("deposit.redeemed.v1")]
public sealed record TermDepositRedeemed(Guid EventId, DateTimeOffset OccurredAt, bool Early, long RewardClawedBack)
    : DomainEvent(EventId, OccurredAt);

[EventType("deposit.cancelled.v1")]
public sealed record TermDepositCancelled(Guid EventId, DateTimeOffset OccurredAt, bool WasFunded) : DomainEvent(EventId, OccurredAt);

/// <summary>
/// A fixed-term deposit that pays its reward up front, funded by a merchant, instead of interest at the end.
/// Opened, then Funded (principal locked), then Active (reward paid), then Matured at the end of the term, then Redeemed.
/// Redeeming before maturity is allowed but takes the reward back, because the merchant paid it for the whole term.
/// </summary>
public sealed class TermDeposit : AggregateRoot<Guid>
{
    private TermDeposit()
    {
    }

    public Guid CustomerId { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public string Currency { get; private set; } = string.Empty;
    public long Principal { get; private set; }
    public int TermDays { get; private set; }
    public int RewardBasisPoints { get; private set; }
    public string Merchant { get; private set; } = string.Empty;
    public long Reward { get; private set; }
    public DateTimeOffset? MaturesAt { get; private set; }
    public TermDepositStatus Status { get; private set; }

    public static long RewardFor(long principal, int basisPoints) => Money.ApplyBasisPoints(principal, basisPoints);

    public static Result<TermDeposit> Open(
        Guid id, Guid customerId, string tenantId, string currency, long principal, int termDays, int rewardBasisPoints, string merchant, DateTimeOffset now)
    {
        if (id == Guid.Empty || customerId == Guid.Empty || string.IsNullOrWhiteSpace(merchant) || merchant.Contains(':'))
        {
            return DepositErrors.Invalid;
        }

        if (principal <= 0 || termDays is < 1 or > 3650 || rewardBasisPoints is < 0 or > 5_000)
        {
            return DepositErrors.Invalid;
        }

        if (currency is not { Length: 3 } || !Lab.SharedKernel.Currency.TryFrom(currency.ToUpperInvariant(), out _))
        {
            return LedgerErrors.InvalidCurrency;
        }

        var deposit = new TermDeposit();
        deposit.Raise(new TermDepositOpened(Guid.CreateVersion7(), now, id, customerId, tenantId, currency.ToUpperInvariant(), principal, termDays, rewardBasisPoints, merchant));
        return deposit;
    }

    public static TermDeposit FromHistory(IEnumerable<IDomainEvent> history)
    {
        var deposit = new TermDeposit();
        deposit.LoadFromHistory(history);
        return deposit;
    }

    public Result MarkFunded(DateTimeOffset now) =>
        Move(TermDepositStatus.Opened, () => Raise(new TermDepositFunded(Guid.CreateVersion7(), now)));

    public Result Activate(DateTimeOffset now) =>
        Move(TermDepositStatus.Funded, () => Raise(new TermDepositActivated(Guid.CreateVersion7(), now, RewardFor(Principal, RewardBasisPoints), now.AddDays(TermDays))));

    public Result Mature(DateTimeOffset now)
    {
        if (Status != TermDepositStatus.Active)
        {
            return DepositErrors.WrongState(Status, "mature");
        }

        if (now < MaturesAt)
        {
            return DepositErrors.NotYetMature;
        }

        Raise(new TermDepositMatured(Guid.CreateVersion7(), now));
        return Result.Success();
    }

    public bool IsMature(DateTimeOffset now) => Status == TermDepositStatus.Matured || (Status == TermDepositStatus.Active && now >= MaturesAt);

    public Result Redeem(DateTimeOffset now) => Redeem(now, !IsMature(now));

    /// <summary>
    /// Records a redemption whose money the book already moved, at the time and with the early or mature release the book holds, so a
    /// retry that comes back after the term ended still tells the story the book tells. See docs/LEDGER.md.
    /// </summary>
    public Result Redeem(DateTimeOffset at, bool early)
    {
        if (Status is not (TermDepositStatus.Active or TermDepositStatus.Matured))
        {
            return DepositErrors.WrongState(Status, "redeem");
        }

        Raise(new TermDepositRedeemed(Guid.CreateVersion7(), at, early, early ? Reward : 0));
        return Result.Success();
    }

    public Result Cancel(DateTimeOffset now)
    {
        if (Status is not (TermDepositStatus.Opened or TermDepositStatus.Funded))
        {
            return DepositErrors.WrongState(Status, "cancel");
        }

        Raise(new TermDepositCancelled(Guid.CreateVersion7(), now, Status == TermDepositStatus.Funded));
        return Result.Success();
    }

    private Result Move(TermDepositStatus from, Action raise)
    {
        if (Status != from)
        {
            return DepositErrors.WrongState(Status, "advance");
        }

        raise();
        return Result.Success();
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case TermDepositOpened e:
                Id = e.DepositId;
                CustomerId = e.CustomerId;
                TenantId = e.TenantId;
                Currency = e.Currency;
                Principal = e.Principal;
                TermDays = e.TermDays;
                RewardBasisPoints = e.RewardBasisPoints;
                Merchant = e.Merchant;
                Status = TermDepositStatus.Opened;
                break;
            case TermDepositFunded:
                Status = TermDepositStatus.Funded;
                break;
            case TermDepositActivated e:
                Reward = e.Reward;
                MaturesAt = e.MaturesAt;
                Status = TermDepositStatus.Active;
                break;
            case TermDepositMatured:
                Status = TermDepositStatus.Matured;
                break;
            case TermDepositRedeemed:
                Status = TermDepositStatus.Redeemed;
                break;
            case TermDepositCancelled:
                Status = TermDepositStatus.Cancelled;
                break;
        }
    }
}

public static class DepositErrors
{
    public static readonly Error Invalid = Error.Validation("deposit.invalid", "The deposit terms are not valid.");
    public static readonly Error NotYetMature = Error.BusinessRule("deposit.not_yet_mature", "The term has not ended yet.");

    /// <summary>
    /// The deposit this Idempotency-Key opened could not be funded and was cancelled, so the key's write ended without moving money. A retry
    /// answers with this error, not with the deposit, because the first attempt failed too; another try needs a new key.
    /// </summary>
    public static Error CancelledOnOpen(Guid depositId) =>
        Error.BusinessRule("deposit.cancelled", $"The deposit {depositId} opened with this Idempotency-Key was cancelled and holds no money. Send a new Idempotency-Key to open another one.");

    public static Error WrongState(TermDepositStatus status, string action) =>
        Error.Conflict("deposit.wrong_state", $"A deposit that is {status} cannot {action}.");
}
