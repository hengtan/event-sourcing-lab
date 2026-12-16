using System.Security.Cryptography;
using System.Text;
using Lab.SharedKernel;

namespace Lab.Ledger.Domain;

public enum OpsStatus
{
    Open,
    InProgress,
    Resolved,
}

public sealed record OpsHistoryEntry(DateTimeOffset At, string Actor, string Action, string? Note);

/// <summary>
/// One thing a person has to look at: a divergence between the book and the bank, a message that could not be processed.
/// It always has a deadline, and it cannot be closed before it has an owner and a written reason.
/// </summary>
public sealed record OpsItem(
    Guid Id, string TenantId, string Kind, string Subject, string Detail, DateTimeOffset OpenedAt, DateTimeOffset DueAt,
    string? Owner, OpsStatus Status, string? Resolution, DateTimeOffset? ResolvedAt, int Version, IReadOnlyList<OpsHistoryEntry> History)
{
    public const string DeadLetterKind = "dead_letter";

    /// <summary>The same problem always gets the same id, so reconciling twice finds the item that is already open instead of opening a second one.</summary>
    public static Guid IdFor(string tenantId, string kind, string subject)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}|{kind}|{subject}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    public static OpsItem Open(string tenantId, string kind, string subject, string detail, DateTimeOffset now) =>
        new(IdFor(tenantId, kind, subject), tenantId, kind, subject, detail, now, now + OpsPolicy.SlaFor(kind), null, OpsStatus.Open, null, null, 1,
            [new OpsHistoryEntry(now, "system", "opened", detail)]);

    public bool IsOverdue(DateTimeOffset now) => Status != OpsStatus.Resolved && now > DueAt;

    public bool ClosedInTime => Status == OpsStatus.Resolved && ResolvedAt <= DueAt;

    public Result<OpsItem> Assign(string owner, string actor, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            return OpsErrors.OwnerRequired;
        }

        if (Status == OpsStatus.InProgress && string.Equals(Owner, owner, StringComparison.Ordinal))
        {
            return this;
        }

        if (Status == OpsStatus.Resolved)
        {
            return OpsErrors.AlreadyResolved;
        }

        return this with
        {
            Owner = owner, Status = OpsStatus.InProgress, Version = Version + 1,
            History = [.. History, new OpsHistoryEntry(now, actor, "assigned", owner)],
        };
    }

    public Result<OpsItem> Resolve(string resolution, string actor, DateTimeOffset now)
    {
        if (Status == OpsStatus.Resolved && string.Equals(Resolution, resolution, StringComparison.Ordinal))
        {
            return this;
        }

        if (Status == OpsStatus.Resolved)
        {
            return OpsErrors.AlreadyResolved;
        }

        if (string.IsNullOrWhiteSpace(Owner))
        {
            return OpsErrors.NeedsOwner;
        }

        if (string.IsNullOrWhiteSpace(resolution))
        {
            return OpsErrors.ResolutionRequired;
        }

        return this with
        {
            Status = OpsStatus.Resolved, Resolution = resolution, ResolvedAt = now, Version = Version + 1,
            History = [.. History, new OpsHistoryEntry(now, actor, "resolved", resolution)],
        };
    }

    /// <summary>The book and the bank agree again (a late webhook arrived, a retry converged). Nobody has to close it by hand.</summary>
    public OpsItem Converge(DateTimeOffset now) =>
        this with
        {
            Status = OpsStatus.Resolved, Resolution = "The book and the bank agree again.", ResolvedAt = now, Version = Version + 1,
            History = [.. History, new OpsHistoryEntry(now, "system", "converged", null)],
        };

    /// <summary>The same problem came back after someone closed it. It opens again with a fresh deadline and keeps its owner and history.</summary>
    public OpsItem Reopen(string detail, DateTimeOffset now) =>
        this with
        {
            Status = Owner is null ? OpsStatus.Open : OpsStatus.InProgress, Detail = detail, DueAt = now + OpsPolicy.SlaFor(Kind), Resolution = null, ResolvedAt = null,
            Version = Version + 1, History = [.. History, new OpsHistoryEntry(now, "system", "reopened", detail)],
        };
}

/// <summary>
/// The kinds a bank answer opens when it cannot be read as a definite outcome. The money stays where it was (held, never settled or released)
/// until the bank or a person says what happened.
/// </summary>
public static class BankOpsKinds
{
    /// <summary>We sent a payout and do not know whether the bank took it: a timeout, an unreadable body, an unknown status, a transfer that is not ours.</summary>
    public const string OutcomeUnknown = "bank.outcome_unknown";

    /// <summary>A signed bank webhook that could not be applied: an unknown type, a different amount, an outcome that contradicts the book, the wrong bank.</summary>
    public const string EventUnapplied = "bank.event_unapplied";
}

/// <summary>
/// The kinds the book integrity check opens when the book no longer agrees with itself. Neither closes on its own: a book changed outside the
/// service is an incident, and a resolved item reopens until the owner repairs the book. A drifted balance is rebuilt from its postings and an
/// unbalanced journal is accepted after a correcting journal, because a journal booked through the service never clears either.
/// </summary>
public static class BookIntegrityKinds
{
    /// <summary>The balance table says one thing and the postings of the account add up to another.</summary>
    public const string BalanceDrift = "ledger.balance_drift";

    /// <summary>A journal whose lines no longer add up to zero, or that has no lines at all.</summary>
    public const string UnbalancedJournal = "ledger.unbalanced_journal";
}

public static class OpsPolicy
{
    /// <summary>Money that may be in the wrong place, or a book that no longer adds up, gets four hours. A message that failed, a day.</summary>
    public static TimeSpan SlaFor(string kind) =>
        kind switch
        {
            nameof(DivergenceKind.StatusMismatch) or nameof(DivergenceKind.MissingAtBank) or nameof(DivergenceKind.AmountMismatch)
                or BankOpsKinds.OutcomeUnknown or BankOpsKinds.EventUnapplied
                or BookIntegrityKinds.BalanceDrift or BookIntegrityKinds.UnbalancedJournal => TimeSpan.FromHours(4),
            nameof(DivergenceKind.UnknownAtLedger) => TimeSpan.FromHours(8),
            _ => TimeSpan.FromHours(24),
        };
}

public static class OpsErrors
{
    public static readonly Error OwnerRequired = Error.Validation("ops.owner_required", "An item needs an owner.");
    public static readonly Error NeedsOwner = Error.BusinessRule("ops.needs_owner", "Take the item first: nobody can close something nobody owns.");
    public static readonly Error ResolutionRequired = Error.Validation("ops.resolution_required", "Say what was done before closing the item.");
    public static readonly Error AlreadyResolved = Error.Conflict("ops.already_resolved", "That item is already resolved.");
    public static readonly Error NotFound = Error.NotFound("ops.not_found", "That item was not found.");
    public static readonly Error Stale = Error.Conflict("ops.concurrent_update", "Someone else changed the item first. Reload and try again.");
}
