using System.Text.Json;
using Lab.Sagas;
using Lab.SharedKernel;

namespace Lab.Transfers.Application;

public enum AttentionStatus
{
    Open,
    InProgress,
    Resolved,
}

public sealed record AttentionEntry(DateTimeOffset At, string Actor, string Action, string? Note);

public static class TransferContexts
{
    public static TransferContext? Read(SagaInstance saga)
    {
        try
        {
            return JsonSerializer.Deserialize<TransferContext>(saga.ContextJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string NormalizeTenant(string? tenant) => (tenant ?? "default").ToLowerInvariant();

    /// <summary>
    /// The amount in minor units of the transfer's currency, or null when it cannot be counted exactly: the currency was never recorded (a
    /// transfer stored before it was), is not one the lab knows, or the amount has more decimals than the currency allows.
    /// </summary>
    public static long? MinorOf(TransferContext context) =>
        context.Currency is { } code && Money.FromMajor(context.Amount, code) is { IsSuccess: true } money ? money.Value.Minor : null;
}

/// <summary>
/// What a parked transfer puts at risk, read from its saga: the step it stopped on, whether it stopped while undoing that step, why, and the money
/// that left the source and has neither reached the destination nor come back. Past the pivot nothing is at risk any more.
/// </summary>
public sealed record ParkedTransfer(
    Guid TransferId, string TenantId, string Step, bool Compensating, string? Reason, bool MoneyAtRisk, long? AmountAtRiskMinor, string? Currency,
    int SagaVersion)
{
    public static ParkedTransfer? Describe(SagaDefinition<TransferContext> definition, SagaInstance saga)
    {
        if (definition.ParkingOf(saga) is not { } parking || TransferContexts.Read(saga) is not { } context)
        {
            return null;
        }

        var atRisk = definition.IsUnsettled(saga);
        return new ParkedTransfer(
            saga.Id, TransferContexts.NormalizeTenant(context.TenantId), parking.Step, parking.Compensating, saga.FailureReason ?? (saga.History.Count > 0 ? saga.History[^1] : null),
            atRisk, atRisk ? TransferContexts.MinorOf(context) : 0, context.Currency, saga.Version);
    }

    public string Detail =>
        $"{(Compensating ? $"Undoing {Step}" : Step)} ran out of retries{(!Compensating && MoneyAtRisk ? " with its outcome unknown" : string.Empty)}: " +
        $"{(Reason ?? "no reason recorded").TrimEnd('.')}. " +
        (MoneyAtRisk ? $"Money at risk: {(AmountAtRiskMinor is { } minor ? $"{minor} minor units of {Currency}" : "the transfer amount, which cannot be counted in minor units")}." : "No money at risk.");
}

/// <summary>
/// One parked transfer a person has to look at, modelled on the Ledger's ops queue: it always has a deadline and records where the saga stopped,
/// why and how much money is at risk. It cannot be closed by hand. The way out is to resume or compensate the transfer, and the item closes by
/// itself once the saga finishes, because only then is the money settled one way or the other.
/// </summary>
public sealed record AttentionItem(
    Guid TransferId, string TenantId, string Step, bool Compensating, string? Reason, bool MoneyAtRisk, long? AmountAtRiskMinor, string? Currency,
    DateTimeOffset OpenedAt, DateTimeOffset DueAt, string? Owner, AttentionStatus Status, string? Resolution, DateTimeOffset? ResolvedAt,
    int ParkedVersion, int Version, IReadOnlyList<AttentionEntry> History)
{
    public const string SystemActor = "system";

    public static AttentionItem Open(ParkedTransfer parked, DateTimeOffset now) =>
        new(parked.TransferId, parked.TenantId, parked.Step, parked.Compensating, parked.Reason, parked.MoneyAtRisk, parked.AmountAtRiskMinor, parked.Currency,
            now, now + AttentionPolicy.SlaFor(parked.MoneyAtRisk), null, AttentionStatus.Open, null, null, parked.SagaVersion, 1,
            [new AttentionEntry(now, SystemActor, "opened", parked.Detail)]);

    public bool IsOverdue(DateTimeOffset now) => Status != AttentionStatus.Resolved && now > DueAt;

    /// <summary>True when this item is about an older parking of the saga, or was closed: the saga parked again and the item has to follow it.</summary>
    public bool IsBehind(ParkedTransfer parked) => Status == AttentionStatus.Resolved || ParkedVersion != parked.SagaVersion;

    /// <summary>The saga parked again, after someone acted or after the item closed. It gets a fresh deadline and keeps its owner and its history.</summary>
    public AttentionItem ParkedAgain(ParkedTransfer parked, DateTimeOffset now) =>
        this with
        {
            Step = parked.Step, Compensating = parked.Compensating, Reason = parked.Reason, MoneyAtRisk = parked.MoneyAtRisk,
            AmountAtRiskMinor = parked.AmountAtRiskMinor, Currency = parked.Currency, DueAt = now + AttentionPolicy.SlaFor(parked.MoneyAtRisk),
            Status = Owner is null ? AttentionStatus.Open : AttentionStatus.InProgress, Resolution = null, ResolvedAt = null, ParkedVersion = parked.SagaVersion,
            Version = Version + 1, History = [.. History, new AttentionEntry(now, SystemActor, "parked_again", parked.Detail)],
        };

    public Result<AttentionItem> Assign(string owner, string actor, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            return AttentionErrors.OwnerRequired;
        }

        if (Status == AttentionStatus.Resolved)
        {
            return AttentionErrors.AlreadyResolved;
        }

        if (Status == AttentionStatus.InProgress && string.Equals(Owner, owner, StringComparison.Ordinal))
        {
            return this;
        }

        return this with
        {
            Owner = owner, Status = AttentionStatus.InProgress, Version = Version + 1,
            History = [.. History, new AttentionEntry(now, actor, "assigned", owner)],
        };
    }

    /// <summary>Someone resumed or compensated the transfer. Whoever acts owns the item if nobody did, and it stays in progress until the saga finishes.</summary>
    public AttentionItem Acted(string action, string actor, string reason, DateTimeOffset now) =>
        this with
        {
            Owner = Owner ?? actor, Status = AttentionStatus.InProgress, Version = Version + 1,
            History = [.. History, new AttentionEntry(now, actor, action, reason)],
        };

    /// <summary>The saga finished, so the money is settled one way or the other and the item closes by itself.</summary>
    public AttentionItem Close(SagaStatus finished, DateTimeOffset now) =>
        this with
        {
            Status = AttentionStatus.Resolved, Resolution = $"The transfer finished as {finished}.", ResolvedAt = now, Version = Version + 1,
            History = [.. History, new AttentionEntry(now, SystemActor, "closed", finished.ToString())],
        };
}

public static class AttentionPolicy
{
    /// <summary>Money that left the source and has not settled gets four hours, the same deadline the Ledger gives a divergence with the bank. Anything else, a day.</summary>
    public static TimeSpan SlaFor(bool moneyAtRisk) => moneyAtRisk ? TimeSpan.FromHours(4) : TimeSpan.FromHours(24);
}

public static class AttentionErrors
{
    public static readonly Error OwnerRequired = Error.Validation("ops.owner_required", "An item needs an owner, named in up to 200 characters.");
    public static readonly Error ReasonRequired = Error.Validation("ops.reason_required", "Say why, in up to 500 characters: the reason goes to the audit trail.");
    public static readonly Error AlreadyResolved = Error.Conflict("ops.already_resolved", "That item is already resolved.");
    public static readonly Error NotFound = Error.NotFound("ops.not_found", "That item was not found.");
    public static readonly Error StatusInvalid = Error.Validation("ops.status_invalid", "Status must be Open, InProgress or Resolved.");
    public static readonly Error TransferNotFound = Error.NotFound("transfer.not_found", "That transfer was not found.");
}

public sealed record TransitTransfer(
    Guid TransferId, string Status, bool Parked, string? Currency, long? AmountMinor, DateTimeOffset Since, long AgeSeconds, string Bucket);

public sealed record TransitTotal(string? Currency, long? AmountMinor, int Transfers);

public sealed record TransitBucket(string Bucket, string? Currency, long? AmountMinor, int Transfers);

/// <summary>
/// Money in transit for one tenant: every transfer whose debit has neither reached the destination nor come back, totalled per currency and per
/// age bucket, oldest first. A transfer whose currency was not recorded is counted but never added to an amount.
/// </summary>
public sealed record MoneyInTransit(
    string TenantId, DateTimeOffset AsOf, int Transfers, long OldestAgeSeconds, IReadOnlyList<TransitTotal> Totals, IReadOnlyList<TransitBucket> Buckets,
    IReadOnlyList<TransitTransfer> Lines, bool Truncated)
{
    public const int MaxLines = 200;

    public static readonly IReadOnlyList<(string Name, TimeSpan Below)> AgeBuckets =
        [("under_5m", TimeSpan.FromMinutes(5)), ("5m_to_1h", TimeSpan.FromHours(1)), ("1h_to_24h", TimeSpan.FromHours(24))];

    public const string OldestBucket = "over_24h";

    public static string BucketOf(TimeSpan age) => AgeBuckets.FirstOrDefault(b => age < b.Below).Name ?? OldestBucket;

    public static DateTimeOffset SinceOf(SagaInstance saga) => saga.StartedAt ?? saga.UpdatedAt;

    public static MoneyInTransit From(
        SagaDefinition<TransferContext> definition, string tenantId, IEnumerable<SagaInstance> candidates, DateTimeOffset now, bool truncated)
    {
        var tenant = TransferContexts.NormalizeTenant(tenantId);
        var lines = new List<TransitTransfer>();
        foreach (var saga in candidates)
        {
            if (!definition.IsUnsettled(saga) || TransferContexts.Read(saga) is not { } context || TransferContexts.NormalizeTenant(context.TenantId) != tenant)
            {
                continue;
            }

            var since = SinceOf(saga);
            var age = now > since ? now - since : TimeSpan.Zero;
            var minor = TransferContexts.MinorOf(context);
            lines.Add(new TransitTransfer(
                saga.Id, saga.Status.ToString(), saga.Status == SagaStatus.NeedsAttention, minor is null ? null : context.Currency, minor, since,
                (long)age.TotalSeconds, BucketOf(age)));
        }

        lines = [.. lines.OrderBy(l => l.Since).ThenBy(l => l.TransferId)];
        var totals = lines.GroupBy(l => l.Currency).OrderBy(g => g.Key ?? "~", StringComparer.Ordinal)
            .Select(g => new TransitTotal(g.Key, Sum(g), g.Count())).ToList();
        var order = AgeBuckets.Select(b => b.Name).Append(OldestBucket).ToList();
        var buckets = lines.GroupBy(l => (l.Bucket, l.Currency))
            .OrderBy(g => order.IndexOf(g.Key.Bucket)).ThenBy(g => g.Key.Currency ?? "~", StringComparer.Ordinal)
            .Select(g => new TransitBucket(g.Key.Bucket, g.Key.Currency, Sum(g), g.Count())).ToList();
        return new MoneyInTransit(
            tenant, now, lines.Count, lines.Count == 0 ? 0 : lines.Max(l => l.AgeSeconds), totals, buckets, [.. lines.Take(MaxLines)],
            truncated || lines.Count > MaxLines);
    }

    private static long? Sum(IEnumerable<TransitTransfer> lines)
    {
        long total = 0;
        foreach (var line in lines)
        {
            if (line.AmountMinor is not { } minor)
            {
                return null;
            }

            total = checked(total + minor);
        }

        return total;
    }
}
