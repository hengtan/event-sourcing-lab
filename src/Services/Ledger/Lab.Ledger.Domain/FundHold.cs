using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Ledger.Domain;

public enum FundHoldStatus
{
    Active,
    Captured,
    Released,
    Expired,
}

[EventType("fund-hold.placed.v1")]
public sealed record FundHoldPlaced(
    Guid EventId, DateTimeOffset OccurredAt, Guid HoldId, Guid CustomerId, string TenantId, string Currency, long Amount, string Merchant, DateTimeOffset ExpiresAt)
    : DomainEvent(EventId, OccurredAt);

[EventType("fund-hold.captured.v1")]
public sealed record FundHoldCaptured(Guid EventId, DateTimeOffset OccurredAt, long CapturedAmount, long ReleasedAmount) : DomainEvent(EventId, OccurredAt);

[EventType("fund-hold.released.v1")]
public sealed record FundHoldReleased(Guid EventId, DateTimeOffset OccurredAt, long ReleasedAmount) : DomainEvent(EventId, OccurredAt);

[EventType("fund-hold.expired.v1")]
public sealed record FundHoldExpired(Guid EventId, DateTimeOffset OccurredAt, long ReleasedAmount, DateTimeOffset ExpiresAt) : DomainEvent(EventId, OccurredAt);

/// <summary>
/// Money set aside from the wallet until a deadline, like a card authorization at a hotel or a fuel pump. While it is active the held amount
/// is not available to spend. It ends exactly once: captured (all or part, before the deadline, the rest goes back), released, or expired
/// by the worker after the deadline. Which of these wins a race is decided by the book, not by this class (see docs/LEDGER.md).
/// </summary>
public sealed class FundHold : AggregateRoot<Guid>
{
    private FundHold()
    {
    }

    public Guid CustomerId { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public string Currency { get; private set; } = string.Empty;
    public long Amount { get; private set; }
    public long Captured { get; private set; }
    public long Released { get; private set; }
    public string Merchant { get; private set; } = string.Empty;
    public DateTimeOffset PlacedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public FundHoldStatus Status { get; private set; }

    public static Result<FundHold> Place(Guid id, Guid customerId, string tenantId, Money amount, string merchant, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (id == Guid.Empty || customerId == Guid.Empty || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(merchant) || merchant.Contains(':'))
        {
            return FundHoldErrors.Invalid;
        }

        if (CardData.Contains(merchant))
        {
            return CardData.Rejected;
        }

        if (!amount.IsPositive)
        {
            return FundHoldErrors.InvalidAmount;
        }

        if (expiresAt <= now || expiresAt - now > FundHoldPolicy.MaxTerm)
        {
            return FundHoldErrors.InvalidExpiry;
        }

        var hold = new FundHold();
        hold.Raise(new FundHoldPlaced(Guid.CreateVersion7(), now, id, customerId, tenantId, amount.Currency.Code, amount.Minor, merchant, expiresAt));
        return hold;
    }

    public static FundHold FromHistory(IEnumerable<IDomainEvent> history)
    {
        var hold = new FundHold();
        hold.LoadFromHistory(history);
        return hold;
    }

    public bool IsDue(DateTimeOffset now) => Status == FundHoldStatus.Active && now >= ExpiresAt;

    public Result Capture(long amount, DateTimeOffset now)
    {
        if (Status == FundHoldStatus.Expired || IsDue(now))
        {
            return FundHoldErrors.Expired;
        }

        if (Status != FundHoldStatus.Active)
        {
            return FundHoldErrors.WrongState(Status, "capture");
        }

        if (amount <= 0 || amount > Amount)
        {
            return FundHoldErrors.CaptureTooLarge;
        }

        Raise(new FundHoldCaptured(Guid.CreateVersion7(), now, amount, Amount - amount));
        return Result.Success();
    }

    public Result Release(DateTimeOffset now)
    {
        if (Status != FundHoldStatus.Active)
        {
            return FundHoldErrors.WrongState(Status, "release");
        }

        Raise(new FundHoldReleased(Guid.CreateVersion7(), now, Amount));
        return Result.Success();
    }

    public Result Expire(DateTimeOffset now)
    {
        if (Status != FundHoldStatus.Active)
        {
            return FundHoldErrors.WrongState(Status, "expire");
        }

        if (now < ExpiresAt)
        {
            return FundHoldErrors.NotDue;
        }

        Raise(new FundHoldExpired(Guid.CreateVersion7(), now, Amount, ExpiresAt));
        return Result.Success();
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case FundHoldPlaced e:
                Id = e.HoldId;
                CustomerId = e.CustomerId;
                TenantId = e.TenantId;
                Currency = e.Currency;
                Amount = e.Amount;
                Merchant = e.Merchant;
                PlacedAt = e.OccurredAt;
                ExpiresAt = e.ExpiresAt;
                Status = FundHoldStatus.Active;
                break;
            case FundHoldCaptured e:
                Captured = e.CapturedAmount;
                Released = e.ReleasedAmount;
                Status = FundHoldStatus.Captured;
                break;
            case FundHoldReleased e:
                Released = e.ReleasedAmount;
                Status = FundHoldStatus.Released;
                break;
            case FundHoldExpired e:
                Released = e.ReleasedAmount;
                Status = FundHoldStatus.Expired;
                break;
        }
    }
}

public static class FundHoldPolicy
{
    /// <summary>The longest a hold may last. Card networks keep an authorization for days, not months.</summary>
    public static readonly TimeSpan MaxTerm = TimeSpan.FromDays(30);
}

public static class FundHoldErrors
{
    public static readonly Error Invalid = Error.Validation("fund_hold.invalid", "The hold is not valid.");
    public static readonly Error InvalidAmount = Error.Validation("fund_hold.invalid_amount", "A hold must be a positive amount.");
    public static readonly Error InvalidExpiry = Error.Validation("fund_hold.invalid_expiry", "A hold must expire in the future and within 30 days.");
    public static readonly Error CaptureTooLarge = Error.BusinessRule("fund_hold.capture_too_large", "A capture must be positive and no more than the held amount.");
    public static readonly Error Expired = Error.BusinessRule("fund_hold.expired", "The hold has expired; its money went back to the wallet and it can no longer be captured.");
    public static readonly Error NotDue = Error.Conflict("fund_hold.not_due", "The hold has not reached its expiry yet.");
    public static readonly Error AlreadyClosed = Error.Conflict("fund_hold.already_closed", "The hold was already closed by another request.");
    public static readonly Error KeyReused = LedgerErrors.KeyReused;

    public static Error WrongState(FundHoldStatus status, string action) =>
        Error.Conflict("fund_hold.wrong_state", $"A hold that is {status} cannot {action}.");
}
