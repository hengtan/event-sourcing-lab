using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Ledger.Domain;

public enum PayoutStatus
{
    Requested,
    Submitted,
    Settled,
    Failed,
}

[EventType("payout.requested.v1")]
public sealed record PayoutRequested(
    Guid EventId, DateTimeOffset OccurredAt, Guid PayoutId, Guid CustomerId, string TenantId, string Currency, long Amount, string Destination)
    : DomainEvent(EventId, OccurredAt);

[EventType("payout.submitted.v1")]
public sealed record PayoutSubmitted(Guid EventId, DateTimeOffset OccurredAt, string TransferId) : DomainEvent(EventId, OccurredAt);

[EventType("payout.settled.v1")]
public sealed record PayoutSettled(Guid EventId, DateTimeOffset OccurredAt) : DomainEvent(EventId, OccurredAt);

[EventType("payout.failed.v1")]
public sealed record PayoutFailed(Guid EventId, DateTimeOffset OccurredAt, string Reason) : DomainEvent(EventId, OccurredAt);

/// <summary>
/// Money leaving through a bank. The customer's money is held the moment it is requested, then the bank settles it or refuses it.
/// The bank can tell us things in any order and more than once, so the outcome steps accept a repeat, accept arriving before the submit,
/// and refuse a contradiction (settled after failed, or the reverse) instead of guessing which one is true.
/// </summary>
public sealed class Payout : AggregateRoot<Guid>
{
    private Payout()
    {
    }

    public Guid CustomerId { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public string Currency { get; private set; } = string.Empty;
    public long Amount { get; private set; }
    public string Destination { get; private set; } = string.Empty;
    public string? TransferId { get; private set; }
    public string? FailureReason { get; private set; }
    public PayoutStatus Status { get; private set; }

    public static Result<Payout> Request(Guid id, Guid customerId, string tenantId, string currency, long amount, string destination, DateTimeOffset now)
    {
        if (id == Guid.Empty || customerId == Guid.Empty || amount <= 0 || string.IsNullOrWhiteSpace(destination))
        {
            return PayoutErrors.Invalid;
        }

        if (currency is not { Length: 3 } || !Lab.SharedKernel.Currency.TryFrom(currency.ToUpperInvariant(), out _))
        {
            return LedgerErrors.InvalidCurrency;
        }

        var payout = new Payout();
        payout.Raise(new PayoutRequested(Guid.CreateVersion7(), now, id, customerId, tenantId, currency.ToUpperInvariant(), amount, destination));
        return payout;
    }

    public static Payout FromHistory(IEnumerable<IDomainEvent> history)
    {
        var payout = new Payout();
        payout.LoadFromHistory(history);
        return payout;
    }

    public Result MarkSubmitted(string transferId, DateTimeOffset now)
    {
        if (Status != PayoutStatus.Requested)
        {
            return Result.Success();
        }

        Raise(new PayoutSubmitted(Guid.CreateVersion7(), now, transferId));
        return Result.Success();
    }

    public Result Settle(DateTimeOffset now)
    {
        switch (Status)
        {
            case PayoutStatus.Settled:
                return Result.Success();
            case PayoutStatus.Failed:
                return PayoutErrors.ConflictingOutcome(Status, "settled");
        }

        Raise(new PayoutSettled(Guid.CreateVersion7(), now));
        return Result.Success();
    }

    public Result Fail(string reason, DateTimeOffset now)
    {
        switch (Status)
        {
            case PayoutStatus.Failed:
                return Result.Success();
            case PayoutStatus.Settled:
                return PayoutErrors.ConflictingOutcome(Status, "failed");
        }

        Raise(new PayoutFailed(Guid.CreateVersion7(), now, reason));
        return Result.Success();
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case PayoutRequested e:
                Id = e.PayoutId;
                CustomerId = e.CustomerId;
                TenantId = e.TenantId;
                Currency = e.Currency;
                Amount = e.Amount;
                Destination = e.Destination;
                Status = PayoutStatus.Requested;
                break;
            case PayoutSubmitted e:
                TransferId = e.TransferId;
                Status = PayoutStatus.Submitted;
                break;
            case PayoutSettled:
                Status = PayoutStatus.Settled;
                break;
            case PayoutFailed e:
                FailureReason = e.Reason;
                Status = PayoutStatus.Failed;
                break;
        }
    }
}

public static class PayoutErrors
{
    public static readonly Error Invalid = Error.Validation("payout.invalid", "The payout is not valid.");
    public static readonly Error UnknownReference = Error.NotFound("payout.unknown_reference", "No payout has that reference.");
    public static readonly Error AmountMismatch = Error.Conflict("payout.amount_mismatch", "The bank reports a different amount than the one we sent.");
    public static readonly Error BankUnavailable = Error.Conflict("payout.bank_unavailable", "The bank could not be reached. The money stays held and the payout will be tried again.");

    public static readonly Error OutcomeUnknown = Error.Conflict(
        "payout.bank_outcome_unknown", "The bank answered, but not with an outcome we can trust. The money stays held and the case is in the ops queue.");

    public static readonly Error UnknownEventType = Error.Validation(
        "payout.unknown_event_type", "The bank sent an event type this ledger does not know. Nothing moved and the event is in the ops queue.");

    public static Error ConflictingOutcome(PayoutStatus status, string reported) =>
        Error.Conflict("payout.conflicting_outcome", $"The bank says this payout {reported}, but it already {(status == PayoutStatus.Settled ? "settled" : "failed")}. No money moved. Reconciliation must decide.");
}
