using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

public static class EvidenceBounds
{
    public const int DefaultEvents = 50;
    public const int MaxEvents = 200;
    public const int DefaultWindowHours = 24;
    public const int MaxWindowHours = 168;
}

public sealed record EvidenceQuery(Guid? ItemId, string? Currency, string? Reference, DateTimeOffset? AsOf, long? Revision, int MaxEvents, int WindowHours);

public sealed record EvidenceItem(Guid Id, string Kind, string Subject, string Status, string Detail, DateTimeOffset OpenedAt);

public sealed record EvidencePayoutEvent(long Revision, string Type, DateTimeOffset OccurredAt, bool Applied);

public sealed record EvidencePayout(
    Guid Id, Guid CustomerId, string Currency, long AmountMinor, string Destination, string? StatusAsOf, string? TransferId, string? FailureReason,
    int EventsApplied, long? LastRevisionApplied, int EventsTotal, IReadOnlyList<EvidencePayoutEvent> Events);

public sealed record EvidenceJournal(string Reference, DateTimeOffset At, long ClearingMinor, bool AfterAsOf);

public sealed record EvidenceBankLine(string Reference, string TransferId, long AmountMinor, string Currency, DateTimeOffset BookedAt);

public sealed record DivergenceEvidence(
    string TenantId, string Kind, string Reference, string? Currency, DateTimeOffset AsOf, long? Revision, DateTimeOffset WindowFrom, DateTimeOffset WindowTo,
    int MaxEvents, EvidenceItem? Item, EvidencePayout? Payout, IReadOnlyList<EvidenceJournal> PayoutJournals, long? BookSettledMinor,
    long? ClearingBalanceAsOfMinor, int ClearingJournalsApplied, IReadOnlyList<EvidenceJournal> ClearingJournalsNearby, bool Truncated,
    string BankStatement, EvidenceBankLine? BankLine);

public static class EvidenceErrors
{
    public static readonly Error TargetRequired = Error.Validation(
        "evidence.target_required", "Pass an itemId, or a currency and a reference.");

    public static readonly Error CurrencyInvalid = Error.Validation("evidence.currency_invalid", "Currency must be a three-letter code.");

    public static readonly Error BoundsExceeded = Error.Validation(
        "evidence.bounds_exceeded", $"maxEvents goes from 1 to {EvidenceBounds.MaxEvents} and windowHours from 1 to {EvidenceBounds.MaxWindowHours}.");

    public static readonly Error RevisionInvalid = Error.Validation("evidence.revision_invalid", "revision cannot be negative.");

    public static readonly Error AsOfOutOfRange = Error.Validation("evidence.as_of_out_of_range", "asOf must fall between 1970 and 9000.");
}

/// <summary>
/// Gathers what a person, or a read-only agent, needs to understand one divergence between the book and the bank: the payout rebuilt from
/// its own events as they stood at an instant or a revision, the journals of that payout, the clearing balance at that instant, and the
/// bank's line. It only reads: it never opens, converges or closes an ops item, posts a journal or appends an event.
/// </summary>
public sealed class DivergenceEvidenceService(
    IOpsStore ops, IJournalStore journals, IEventStore events, IBankingProviderRegistry banks, TimeProvider time)
{
    public async Task<Result<DivergenceEvidence>> GetAsync(string tenantId, EvidenceQuery query, CancellationToken ct)
    {
        if (query.MaxEvents is < 1 or > EvidenceBounds.MaxEvents || query.WindowHours is < 1 or > EvidenceBounds.MaxWindowHours)
        {
            return EvidenceErrors.BoundsExceeded;
        }

        if (query.Revision is < 0)
        {
            return EvidenceErrors.RevisionInvalid;
        }

        if (query.AsOf is { } requested && (requested < DateTimeOffset.UnixEpoch || requested.Year >= 9000))
        {
            return EvidenceErrors.AsOfOutOfRange;
        }

        EvidenceItem? item = null;
        string reference;
        var currency = query.Currency?.ToUpperInvariant();
        if (query.ItemId is { } itemId)
        {
            if (await ops.GetAsync(tenantId, itemId, ct) is not { } found || found.TenantId != tenantId)
            {
                return OpsErrors.NotFound;
            }

            item = new EvidenceItem(found.Id, found.Kind, found.Subject, found.Status.ToString(), found.Detail, found.OpenedAt);
            reference = ReferenceOf(found.Subject);
        }
        else if (!string.IsNullOrWhiteSpace(query.Reference) && !string.IsNullOrWhiteSpace(currency))
        {
            reference = query.Reference.Trim();
        }
        else
        {
            return EvidenceErrors.TargetRequired;
        }

        if (currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetter)))
        {
            return EvidenceErrors.CurrencyInvalid;
        }

        var asOf = query.AsOf ?? item?.OpenedAt ?? time.GetUtcNow();
        var window = TimeSpan.FromHours(query.WindowHours);
        var truncated = false;

        var payout = await PayoutAsOfAsync(tenantId, reference, asOf, query.Revision, query.MaxEvents, ct);
        truncated |= payout is not null && payout.Events.Count < payout.EventsTotal;
        currency ??= payout?.Currency;

        var payoutJournals = new List<EvidenceJournal>();
        long? bookSettled = null;
        if (payout is not null)
        {
            foreach (var step in new[] { "request", "settle", "fail" })
            {
                if (await journals.ByReferenceAsync(tenantId, $"payout:{payout.Id}:{step}", ct) is { } journal)
                {
                    var clearing = ClearingOf(journal, tenantId, journal.Currency);
                    payoutJournals.Add(new EvidenceJournal(journal.Reference, journal.At, clearing, journal.At > asOf));
                    if (step == "settle" && journal.At <= asOf)
                    {
                        bookSettled = clearing;
                    }
                }
            }
        }

        long? clearingBalance = null;
        var clearingApplied = 0;
        var nearby = new List<EvidenceJournal>();
        if (currency is not null)
        {
            var account = AccountCode.Clearing(tenantId, currency);
            var all = (await journals.JournalsAsync(account, ct)).OrderBy(j => j.At).ToList();
            var applied = all.Where(j => j.At <= asOf).ToList();
            clearingBalance = applied.Sum(j => ClearingOf(j, tenantId, currency));
            clearingApplied = applied.Count;
            var inWindow = all.Where(j => j.At >= asOf - window && j.At <= asOf + window).ToList();
            truncated |= inWindow.Count > query.MaxEvents;
            nearby.AddRange(inWindow.Take(query.MaxEvents).Select(j => new EvidenceJournal(j.Reference, j.At, ClearingOf(j, tenantId, currency), j.At > asOf)));
        }

        var (statement, line) = await BankLineAsync(tenantId, reference, currency, ct);
        currency ??= line?.Currency;

        var kind = item?.Kind ?? (statement == "read" ? KindOf(reference, line, bookSettled, payout is not null) : "Unknown");
        return new DivergenceEvidence(
            tenantId, kind, reference, currency, asOf, query.Revision, asOf - window, asOf + window, query.MaxEvents, item, payout, payoutJournals, bookSettled,
            clearingBalance, clearingApplied, nearby, truncated, statement, line);
    }

    /// <summary>A divergence names the bank reference. A webhook that could not be applied adds its type after a colon.</summary>
    private static string ReferenceOf(string subject)
    {
        var colon = subject.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 || subject.StartsWith("statement:", StringComparison.Ordinal) ? subject : subject[..colon];
    }

    private static long ClearingOf(Journal journal, string tenantId, string currency) =>
        journal.Postings.Where(p => p.Account == AccountCode.Clearing(tenantId, currency)).Sum(p => p.Amount);

    /// <summary>Time travel: folds only the events that had happened by the instant, and no further than the revision when one is given.</summary>
    private async Task<EvidencePayout?> PayoutAsOfAsync(string tenantId, string reference, DateTimeOffset asOf, long? revision, int maxEvents, CancellationToken ct)
    {
        if (!Guid.TryParseExact(reference, "N", out var id) && !Guid.TryParse(reference, out id))
        {
            return null;
        }

        var stream = await events.ReadStreamAsync(StreamId.For(ServiceCollectionExtensions.PayoutCategory, id), 0, ct);
        if (stream.Count == 0 || stream[0].Data is not PayoutRequested requested || requested.TenantId != tenantId)
        {
            return null;
        }

        var visible = stream.Where(e => e.Data.OccurredAt <= asOf && (revision is null || e.Revision <= revision)).ToList();
        var applied = visible.Select(e => e.Revision).ToHashSet();
        var state = visible.Count == 0 ? null : Payout.FromHistory(visible.Select(e => e.Data));
        var listed = stream.Take(maxEvents)
            .Select(e => new EvidencePayoutEvent(e.Revision, TypeOf(e.Data), e.Data.OccurredAt, applied.Contains(e.Revision)))
            .ToList();
        return new EvidencePayout(
            id, requested.CustomerId, requested.Currency, requested.Amount, requested.Destination, state?.Status.ToString(), state?.TransferId, state?.FailureReason,
            visible.Count, visible.Count == 0 ? null : visible[^1].Revision, stream.Count, listed);
    }

    private static string TypeOf(IDomainEvent e) => e switch
    {
        PayoutRequested => "payout.requested",
        PayoutSubmitted => "payout.submitted",
        PayoutSettled => "payout.settled",
        PayoutFailed => "payout.failed",
        _ => e.GetType().Name,
    };

    /// <summary>The bank's statement is read as it is now: a bank has no history to replay. A bank that cannot answer is reported, never retried or queued.</summary>
    private async Task<(string Statement, EvidenceBankLine? Line)> BankLineAsync(string tenantId, string reference, string? currency, CancellationToken ct)
    {
        IReadOnlyList<BankStatementLine> lines;
        try
        {
            lines = await banks.For(tenantId).Provider.GetStatementAsync(ct);
        }
        catch (BankNotConfiguredException)
        {
            return ("not_configured", null);
        }
        catch (BankUnavailableException)
        {
            return ("unavailable", null);
        }
        catch (BankOutcomeUnknownException)
        {
            return ("unreadable", null);
        }

        var line = lines.FirstOrDefault(l => l.Reference == reference && (currency is null || string.Equals(l.Currency, currency, StringComparison.OrdinalIgnoreCase)));
        return ("read", line is null ? null : new EvidenceBankLine(line.Reference, line.TransferId, line.AmountMinor, line.Currency.ToUpperInvariant(), line.BookedAt));
    }

    /// <summary>Without an item, the same comparison the reconciliation runs decides the kind, for this one reference.</summary>
    private static string KindOf(string reference, EvidenceBankLine? line, long? bookSettled, bool payoutExists)
    {
        BankEntry[] bank = line is null ? [] : [new BankEntry(reference, line.AmountMinor)];
        BookEntry[] book = bookSettled is null ? [] : [new BookEntry(reference, bookSettled.Value)];
        var found = Reconciler.Compare(bank, book, _ => payoutExists);
        return found.Count == 0 ? "None" : found[0].Kind.ToString();
    }
}
