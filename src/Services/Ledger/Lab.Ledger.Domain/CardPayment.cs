using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Ledger.Domain;

public enum CardPaymentStatus
{
    Authorized,
    Captured,
    Settled,
    Reversed,
    Refunded,
}

[EventType("card.authorized.v1")]
public sealed record CardAuthorized(
    Guid EventId, DateTimeOffset OccurredAt, Guid PaymentId, Guid CustomerId, string TenantId, string Currency, long Amount, string Merchant)
    : DomainEvent(EventId, OccurredAt);

[EventType("card.captured.v1")]
public sealed record CardCaptured(Guid EventId, DateTimeOffset OccurredAt, long CapturedAmount) : DomainEvent(EventId, OccurredAt);

[EventType("card.settled.v1")]
public sealed record CardSettled(Guid EventId, DateTimeOffset OccurredAt) : DomainEvent(EventId, OccurredAt);

[EventType("card.reversed.v1")]
public sealed record CardReversed(Guid EventId, DateTimeOffset OccurredAt) : DomainEvent(EventId, OccurredAt);

[EventType("card.refunded.v1")]
public sealed record CardRefunded(Guid EventId, DateTimeOffset OccurredAt, long RefundedAmount) : DomainEvent(EventId, OccurredAt);

/// <summary>
/// The four steps of a card payment as explicit states. Authorize holds the money, capture takes what was really spent
/// (possibly less) and frees the rest, settle pays the merchant, reverse frees an authorization nobody captured,
/// refund gives back a captured payment that has not settled yet.
/// </summary>
public sealed class CardPayment : AggregateRoot<Guid>
{
    private CardPayment()
    {
    }

    public Guid CustomerId { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public string Currency { get; private set; } = string.Empty;
    public long Authorized { get; private set; }
    public long Captured { get; private set; }
    public string Merchant { get; private set; } = string.Empty;
    public CardPaymentStatus Status { get; private set; }

    public static Result<CardPayment> Authorize(Guid id, Guid customerId, string tenantId, string currency, long amount, string merchant, DateTimeOffset now)
    {
        if (id == Guid.Empty || customerId == Guid.Empty || amount <= 0 || string.IsNullOrWhiteSpace(merchant) || merchant.Contains(':'))
        {
            return CardErrors.Invalid;
        }

        if (CardData.Contains(merchant))
        {
            return CardData.Rejected;
        }

        if (currency is not { Length: 3 } || !Lab.SharedKernel.Currency.TryFrom(currency.ToUpperInvariant(), out _))
        {
            return LedgerErrors.InvalidCurrency;
        }

        var payment = new CardPayment();
        payment.Raise(new CardAuthorized(Guid.CreateVersion7(), now, id, customerId, tenantId, currency.ToUpperInvariant(), amount, merchant));
        return payment;
    }

    public static CardPayment FromHistory(IEnumerable<IDomainEvent> history)
    {
        var payment = new CardPayment();
        payment.LoadFromHistory(history);
        return payment;
    }

    /// <summary>The most a clearing may take: the authorization plus the tolerance. A tip or a fuel pump clears for more than it authorized, and the network obliges the issuer to pay.</summary>
    public long MaxCapture(int overCaptureBasisPoints) =>
        (long)Int128.Min((Int128)Authorized + Money.ApplyBasisPoints(Authorized, overCaptureBasisPoints), long.MaxValue);

    public Result Capture(long amount, DateTimeOffset now, int overCaptureBasisPoints = 0)
    {
        if (Status != CardPaymentStatus.Authorized)
        {
            return CardErrors.WrongState(Status, "capture");
        }

        if (amount <= 0 || amount > MaxCapture(overCaptureBasisPoints))
        {
            return CardErrors.CaptureTooLarge;
        }

        Raise(new CardCaptured(Guid.CreateVersion7(), now, amount));
        return Result.Success();
    }

    public Result Settle(DateTimeOffset now)
    {
        if (Status != CardPaymentStatus.Captured)
        {
            return CardErrors.WrongState(Status, "settle");
        }

        Raise(new CardSettled(Guid.CreateVersion7(), now));
        return Result.Success();
    }

    public Result Reverse(DateTimeOffset now)
    {
        if (Status != CardPaymentStatus.Authorized)
        {
            return CardErrors.WrongState(Status, "reverse");
        }

        Raise(new CardReversed(Guid.CreateVersion7(), now));
        return Result.Success();
    }

    public Result Refund(DateTimeOffset now)
    {
        if (Status != CardPaymentStatus.Captured)
        {
            return CardErrors.WrongState(Status, "refund");
        }

        Raise(new CardRefunded(Guid.CreateVersion7(), now, Captured));
        return Result.Success();
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case CardAuthorized e:
                Id = e.PaymentId;
                CustomerId = e.CustomerId;
                TenantId = e.TenantId;
                Currency = e.Currency;
                Authorized = e.Amount;
                Merchant = e.Merchant;
                Status = CardPaymentStatus.Authorized;
                break;
            case CardCaptured e:
                Captured = e.CapturedAmount;
                Status = CardPaymentStatus.Captured;
                break;
            case CardSettled:
                Status = CardPaymentStatus.Settled;
                break;
            case CardReversed:
                Status = CardPaymentStatus.Reversed;
                break;
            case CardRefunded:
                Status = CardPaymentStatus.Refunded;
                break;
        }
    }
}

public static class CardPolicy
{
    /// <summary>How far above the authorization a network clearing may go: 20 percent, the usual tip and fuel allowance.</summary>
    public const int NetworkOverCaptureBasisPoints = 2_000;
}

public static class CardErrors
{
    public static readonly Error Invalid = Error.Validation("card.invalid", "The card payment is not valid.");
    public static readonly Error CaptureTooLarge = Error.BusinessRule("card.capture_too_large", "A capture must be positive and no more than the authorization.");

    public static readonly Error AlreadyClosed = Error.Conflict("card.already_closed", "The authorization was already captured or reversed by another request.");

    public static Error WrongState(CardPaymentStatus status, string action) =>
        Error.Conflict("card.wrong_state", $"A card payment that is {status} cannot {action}.");
}
