using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

/// <summary>Lists a tenant's journals by reference prefix, in the order they were posted. Only the internal reconciliation reads the book this way.</summary>
public interface IJournalCatalog
{
    Task<IReadOnlyList<Journal>> ByPrefixAsync(string tenantId, string prefix, CancellationToken ct);
}

/// <summary>
/// <see cref="Grace"/> is how long an aggregate must stay still before a divergence on it counts: a command that is still running has
/// posted its journal and not yet appended its event, and that is not a defect. <see cref="Interval"/> is how often the scheduled job runs;
/// zero leaves it off.
/// </summary>
public sealed record InternalReconciliationOptions(TimeSpan Grace, TimeSpan Interval)
{
    public static readonly InternalReconciliationOptions Default = new(TimeSpan.FromMinutes(5), TimeSpan.Zero);
}

public enum InternalAction
{
    /// <summary>The aggregate moved inside the grace period. Nothing is done and nothing is opened; the next run looks again.</summary>
    InGrace,

    /// <summary>The journal proved a step the stream had not recorded, and the step was recorded from the book.</summary>
    Adopted,

    /// <summary>Nothing safe can be done without a person, so the divergence is an ops item with an owner slot and a deadline.</summary>
    OpsItem,
}

public sealed record InternalFinding(string Stream, InternalDivergence Divergence, InternalAction Action);

public sealed record InternalReconciliationReport(
    string TenantId, int Aggregates, int Journals, IReadOnlyList<InternalFinding> Findings, int Adopted, int Opened, int Converged, DateTimeOffset At)
{
    public int Count(InternalDivergenceKind kind) => Findings.Count(f => f.Divergence.Kind == kind);
}

/// <summary>
/// The journals each event of a ledger aggregate stands for, and what each journal in the book says happened, as <see cref="JournalClaim"/>s
/// under the same canonical reference. A step that books under a legacy reference (the old card capture and reverse, the old deposit reward and
/// refund) is read as the shared reference that replaced it, so a book written before the change still reconciles.
/// </summary>
public static class InternalClaims
{
    public static readonly IReadOnlyDictionary<string, string> Prefixes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [ServiceCollectionExtensions.CardCategory] = "card:",
        [ServiceCollectionExtensions.FundHoldCategory] = "fund-hold:",
        [ServiceCollectionExtensions.PayoutCategory] = "payout:",
        [ServiceCollectionExtensions.DepositCategory] = "deposit:",
    };

    public static string? TenantOf(IDomainEvent first) => first switch
    {
        CardAuthorized e => e.TenantId,
        FundHoldPlaced e => e.TenantId,
        PayoutRequested e => e.TenantId,
        TermDepositOpened e => e.TenantId,
        _ => null,
    };

    /// <summary>The aggregate a journal belongs to, read from its reference: the prefix, the aggregate id and the step.</summary>
    public static bool TryParse(string reference, string prefix, out Guid id, out string step)
    {
        id = Guid.Empty;
        step = string.Empty;
        if (!reference.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = reference[prefix.Length..];
        var colon = rest.LastIndexOf(':');
        if (colon < 0 || !Guid.TryParseExact(rest[..colon], "D", out id))
        {
            return false;
        }

        step = rest[(colon + 1)..];
        return true;
    }

    public static (IReadOnlyList<JournalClaim> Stream, IReadOnlyList<JournalClaim> Book) For(
        string category, Guid id, IReadOnlyList<IDomainEvent> events, IReadOnlyList<Journal> journals) => category switch
        {
            ServiceCollectionExtensions.CardCategory => Card(id, events, journals),
            ServiceCollectionExtensions.FundHoldCategory => FundHold(id, events, journals),
            ServiceCollectionExtensions.PayoutCategory => Payout(id, events, journals),
            ServiceCollectionExtensions.DepositCategory => Deposit(id, events, journals),
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Not a ledger category."),
        };

    private static (IReadOnlyList<JournalClaim>, IReadOnlyList<JournalClaim>) Card(Guid id, IReadOnlyList<IDomainEvent> events, IReadOnlyList<Journal> journals)
    {
        var stream = new List<JournalClaim>();
        CardAuthorized? authorized = null;
        var captured = 0L;
        foreach (var e in events)
        {
            switch (e)
            {
                case CardAuthorized a:
                    authorized = a;
                    stream.Add(new(Books.CardAuthorizeReference(id), "authorize", a.Amount));
                    break;
                case CardCaptured c:
                    captured = c.CapturedAmount;
                    stream.Add(new(Books.CardCloseReference(id), "capture", c.CapturedAmount));
                    break;
                case CardReversed:
                    stream.Add(new(Books.CardCloseReference(id), "reverse", authorized?.Amount ?? 0));
                    break;
                case CardSettled:
                    stream.Add(new(Books.CardSettleReference(id), "settle", captured));
                    break;
                case CardRefunded r:
                    stream.Add(new(Books.CardRefundReference(id), "refund", r.RefundedAmount));
                    break;
            }
        }

        var merchant = authorized is null ? null : AccountCode.Merchant(authorized.TenantId, authorized.Merchant, authorized.Currency);
        var book = journals.Select(j =>
        {
            TryParse(j.Reference, "card:", out _, out var step);
            return step switch
            {
                "authorize" => Claim(j, j.Reference, "authorize", Largest(j)),
                "close" or "capture" or "reverse" => CloseClaim(j, Books.CardCloseReference(id), merchant, "reverse"),
                "settle" => Claim(j, j.Reference, "settle", Largest(j)),
                "refund" => Claim(j, j.Reference, "refund", Largest(j)),
                _ => Claim(j, j.Reference, step, Largest(j)),
            };
        }).ToList();
        return (stream, book);
    }

    private static (IReadOnlyList<JournalClaim>, IReadOnlyList<JournalClaim>) FundHold(Guid id, IReadOnlyList<IDomainEvent> events, IReadOnlyList<Journal> journals)
    {
        var stream = new List<JournalClaim>();
        FundHoldPlaced? placed = null;
        foreach (var e in events)
        {
            switch (e)
            {
                case FundHoldPlaced p:
                    placed = p;
                    stream.Add(new(Books.PlaceReference(id), "place", p.Amount));
                    break;
                case FundHoldCaptured c:
                    stream.Add(new(Books.CloseReference(id), "capture", c.CapturedAmount));
                    break;
                case FundHoldReleased r:
                    stream.Add(new(Books.CloseReference(id), "return", r.ReleasedAmount));
                    break;
                case FundHoldExpired x:
                    stream.Add(new(Books.CloseReference(id), "return", x.ReleasedAmount));
                    break;
            }
        }

        var merchant = placed is null ? null : AccountCode.Merchant(placed.TenantId, placed.Merchant, placed.Currency);
        var book = journals.Select(j =>
        {
            TryParse(j.Reference, "fund-hold:", out _, out var step);
            return step switch
            {
                "place" => Claim(j, j.Reference, "place", Largest(j)),
                "close" => CloseClaim(j, j.Reference, merchant, "return"),
                _ => Claim(j, j.Reference, step, Largest(j)),
            };
        }).ToList();
        return (stream, book);
    }

    private static (IReadOnlyList<JournalClaim>, IReadOnlyList<JournalClaim>) Payout(Guid id, IReadOnlyList<IDomainEvent> events, IReadOnlyList<Journal> journals)
    {
        var stream = new List<JournalClaim>();
        var amount = 0L;
        foreach (var e in events)
        {
            switch (e)
            {
                case PayoutRequested r:
                    amount = r.Amount;
                    stream.Add(new($"payout:{id}:request", "request", r.Amount));
                    break;
                case PayoutSettled:
                    stream.Add(new($"payout:{id}:settle", "settle", amount));
                    break;
                case PayoutFailed:
                    stream.Add(new($"payout:{id}:fail", "fail", amount));
                    break;
            }
        }

        var book = journals.Select(j =>
        {
            TryParse(j.Reference, "payout:", out _, out var step);
            return Claim(j, j.Reference, step, Largest(j));
        }).ToList();
        return (stream, book);
    }

    /// <summary>
    /// A deposit cancelled while still Opened may still have had its principal locked by a request that decided earlier. Its cancellation then
    /// stands for that lock and for the refund that returns it, and for nothing otherwise.
    /// </summary>
    private static (IReadOnlyList<JournalClaim>, IReadOnlyList<JournalClaim>) Deposit(Guid id, IReadOnlyList<IDomainEvent> events, IReadOnlyList<Journal> journals)
    {
        var stream = new List<JournalClaim>();
        TermDepositOpened? opened = null;
        var lockedBehindTheCancellation = journals.Any(j => j.Reference == Books.DepositFundReference(id));
        foreach (var e in events)
        {
            var principal = opened?.Principal ?? 0;
            switch (e)
            {
                case TermDepositOpened o:
                    opened = o;
                    break;
                case TermDepositFunded:
                    stream.Add(new(Books.DepositFundReference(id), "fund", principal));
                    break;
                case TermDepositActivated { Reward: > 0 } a:
                    stream.Add(new(Books.DepositOutcomeReference(id), "reward", a.Reward));
                    break;
                case TermDepositCancelled { WasFunded: true }:
                    stream.Add(new(Books.DepositOutcomeReference(id), "refund", principal));
                    break;
                case TermDepositCancelled when lockedBehindTheCancellation:
                    stream.Add(new(Books.DepositFundReference(id), "fund", principal));
                    stream.Add(new(Books.DepositOutcomeReference(id), "refund", principal));
                    break;
                case TermDepositRedeemed r:
                    stream.Add(new(Books.DepositReleaseReference(id), r.RewardClawedBack > 0 ? "early" : "mature", principal));
                    break;
            }
        }

        var funding = opened is null ? null : AccountCode.RewardFunding(opened.TenantId, opened.Merchant, opened.Currency);
        var book = journals.Select(j =>
        {
            TryParse(j.Reference, "deposit:", out _, out var step);
            var fundingLine = funding is null ? 0 : j.Postings.Where(p => p.Account == funding).Sum(p => p.Amount);
            return step switch
            {
                "fund" => Claim(j, j.Reference, "fund", Largest(j)),
                "outcome" or "reward" or "refund" => Claim(j, Books.DepositOutcomeReference(id), fundingLine < 0 ? "reward" : "refund", Largest(j)),
                "release" => Claim(j, j.Reference, fundingLine > 0 ? "early" : "mature", Largest(j)),
                _ => Claim(j, j.Reference, step, Largest(j)),
            };
        }).ToList();
        return (stream, book);
    }

    /// <summary>A close that paid the merchant is a capture of the merchant line; one that did not gave the whole amount back.</summary>
    private static JournalClaim CloseClaim(Journal j, string reference, string? merchant, string giveBack)
    {
        var captured = merchant is null ? 0 : j.Postings.Where(p => p.Account == merchant).Sum(p => p.Amount);
        return captured > 0 ? Claim(j, reference, "capture", captured) : Claim(j, reference, giveBack, Largest(j));
    }

    private static JournalClaim Claim(Journal j, string reference, string transition, long amount) => new(reference, transition, amount, j.At, j.Reference);

    /// <summary>The amount a balanced journal moved: its largest line, which is the whole amount on the side that was not split.</summary>
    private static long Largest(Journal j) => j.Postings.Max(p => Math.Abs(p.Amount));
}

/// <summary>
/// Checks that the book in Postgres and the streams in the event store tell the same story, per tenant, with no distributed transaction
/// between them. Every journal under a ledger prefix and every ledger stream of the tenant is compared through <see cref="InternalClaims"/>.
/// A <see cref="InternalDivergenceKind.JournalWithoutEvent"/> older than the grace period whose step has an adoption rule (a card close,
/// a fund hold close, a deposit outcome) is recorded from the book with the same code the handlers use when they lose a race. Everything else,
/// and above all an <see cref="InternalDivergenceKind.EventWithoutJournal"/>, becomes an ops item and is never corrected here: the book only
/// grows, and inventing a journal from an event would move money nobody approved. Running it again is safe: an adopted step is no longer a
/// divergence, an ops item never opens twice and one whose divergence healed closes itself. See docs/LEDGER.md.
/// </summary>
public sealed class InternalReconciliationService(
    IJournalCatalog catalog, IStreamCatalog streams, IEventStore events, OpsService ops, CardHandlers cards, FundHoldExpiry holds, DepositHandlers deposits,
    IAggregateRepository<CardPayment, Guid> payments, IAggregateRepository<FundHold, Guid> fundHolds, InternalReconciliationOptions options, TimeProvider time)
{
    public static readonly IReadOnlySet<string> OpsKinds = new HashSet<string>(Enum.GetValues<InternalDivergenceKind>().Select(OpsKind), StringComparer.Ordinal);

    public static string OpsKind(InternalDivergenceKind kind) => kind switch
    {
        InternalDivergenceKind.JournalWithoutEvent => "ledger.journal_without_event",
        InternalDivergenceKind.EventWithoutJournal => "ledger.event_without_journal",
        InternalDivergenceKind.AmountMismatch => "ledger.amount_mismatch",
        _ => "ledger.state_mismatch",
    };

    public async Task<IReadOnlyList<InternalReconciliationReport>> RunAsync(IEnumerable<string> tenants, CancellationToken ct)
    {
        var starts = new Dictionary<string, IReadOnlyList<StreamStart>>(StringComparer.Ordinal);
        foreach (var category in InternalClaims.Prefixes.Keys)
        {
            starts[category] = await streams.StartsAsync(category, ct);
        }

        var reports = new List<InternalReconciliationReport>();
        foreach (var tenant in tenants)
        {
            reports.Add(await RunTenantAsync(tenant, starts, ct));
        }

        return reports;
    }

    private async Task<InternalReconciliationReport> RunTenantAsync(string tenant, Dictionary<string, IReadOnlyList<StreamStart>> starts, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var book = new Dictionary<(string Category, Guid Id), List<Journal>>();
        var unattached = new List<Journal>();
        var journalCount = 0;
        foreach (var (category, prefix) in InternalClaims.Prefixes)
        {
            foreach (var journal in await catalog.ByPrefixAsync(tenant, prefix, ct))
            {
                journalCount++;
                if (InternalClaims.TryParse(journal.Reference, prefix, out var id, out _))
                {
                    Of(book, (category, id)).Add(journal);
                }
                else
                {
                    unattached.Add(journal);
                }
            }

            foreach (var start in starts[category].Where(s => InternalClaims.TenantOf(s.First) == tenant))
            {
                if (Guid.TryParseExact(start.Stream.Value[(category.Length + 1)..], "D", out var id))
                {
                    Of(book, (category, id));
                }
            }
        }

        var findings = new List<InternalFinding>();
        var adopted = 0;
        var opened = 0;
        foreach (var ((category, id), journals) in book.OrderBy(b => b.Key.Category, StringComparer.Ordinal).ThenBy(b => b.Key.Id))
        {
            var stream = StreamId.For(category, id).Value;
            var (history, divergences) = await CompareAsync(tenant, category, id, journals, ct);
            if (divergences.Count == 0)
            {
                continue;
            }

            var newest = journals.Select(j => j.At).Concat(history.Select(e => e.OccurredAt)).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            if (now - newest < options.Grace)
            {
                findings.AddRange(divergences.Select(d => new InternalFinding(stream, d, InternalAction.InGrace)));
                continue;
            }

            if (history.Count > 0 && divergences.Any(d => d.Kind == InternalDivergenceKind.JournalWithoutEvent && Adoptable(category, d.Reference))
                && await AdoptAsync(category, id, ct))
            {
                var (_, after) = await CompareAsync(tenant, category, id, journals, ct);
                var recorded = divergences.Where(d => !after.Any(a => a.Kind == d.Kind && a.Reference == d.Reference)).ToList();
                findings.AddRange(recorded.Select(d => new InternalFinding(stream, d, InternalAction.Adopted)));
                adopted += recorded.Count;
                divergences = after;
            }

            foreach (var divergence in divergences)
            {
                opened += await OpenAsync(tenant, stream, divergence, ct);
                findings.Add(new InternalFinding(stream, divergence, InternalAction.OpsItem));
            }
        }

        foreach (var journal in unattached)
        {
            var divergence = new InternalDivergence(InternalDivergenceKind.JournalWithoutEvent, journal.Reference,
                $"The book holds {journal.Reference}, whose reference names no aggregate of the ledger.", null, null, journal.At);
            if (now - journal.At < options.Grace)
            {
                findings.Add(new InternalFinding(string.Empty, divergence, InternalAction.InGrace));
                continue;
            }

            opened += await OpenAsync(tenant, string.Empty, divergence, ct);
            findings.Add(new InternalFinding(string.Empty, divergence, InternalAction.OpsItem));
        }

        var stillDiverging = findings.Where(f => f.Action != InternalAction.Adopted).Select(f => f.Divergence.Reference).ToHashSet(StringComparer.Ordinal);
        var converged = await ops.ConvergeAsync(tenant, OpsKinds, stillDiverging, ct);
        foreach (var finding in findings)
        {
            LabMetrics.InternalDivergence(tenant, finding.Divergence.Kind.ToString(), finding.Action.ToString());
        }

        return new InternalReconciliationReport(tenant, book.Count, journalCount, findings, adopted, opened, converged, now);
    }

    private static List<Journal> Of(Dictionary<(string, Guid), List<Journal>> book, (string, Guid) key)
    {
        if (!book.TryGetValue(key, out var journals))
        {
            journals = [];
            book[key] = journals;
        }

        return journals;
    }

    /// <summary>The stream of the aggregate as this tenant sees it: a stream that belongs to another tenant counts as no stream at all.</summary>
    private async Task<(IReadOnlyList<IDomainEvent> History, IReadOnlyList<InternalDivergence> Divergences)> CompareAsync(
        string tenant, string category, Guid id, IReadOnlyList<Journal> journals, CancellationToken ct)
    {
        IReadOnlyList<IDomainEvent> history = [.. (await events.ReadStreamAsync(StreamId.For(category, id), 0, ct)).Select(e => e.Data)];
        if (history.Count > 0 && InternalClaims.TenantOf(history[0]) != tenant)
        {
            history = [];
        }

        var (stream, booked) = InternalClaims.For(category, id, history, journals);
        return (history, InternalReconciler.Compare(stream, booked));
    }

    private static bool Adoptable(string category, string reference)
    {
        if (!InternalClaims.TryParse(reference, InternalClaims.Prefixes[category], out _, out var step))
        {
            return false;
        }

        return category switch
        {
            ServiceCollectionExtensions.CardCategory => step is "close" or "capture" or "reverse",
            ServiceCollectionExtensions.FundHoldCategory => step is "close",
            ServiceCollectionExtensions.DepositCategory => step is "outcome" or "reward" or "refund",
            _ => false,
        };
    }

    /// <summary>The adoption rules the handlers already use when a request finds the book ahead of the stream, reused as they are.</summary>
    private async Task<bool> AdoptAsync(string category, Guid id, CancellationToken ct)
    {
        switch (category)
        {
            case ServiceCollectionExtensions.CardCategory when await payments.LoadAsync(id, ct) is { } payment:
                return await cards.AdoptCloseAsync(payment, [Books.CardCloseReference(id), .. Books.LegacyCardCloseReferences(id)], ct);
            case ServiceCollectionExtensions.FundHoldCategory when await fundHolds.LoadAsync(id, ct) is { } hold:
                await holds.AdoptCloseFromBookAsync(hold, ct);
                return true;
            case ServiceCollectionExtensions.DepositCategory:
                await deposits.AdoptOutcomeAsync(id, (_, _) => false, ct);
                return true;
            default:
                return false;
        }
    }

    private async Task<int> OpenAsync(string tenant, string stream, InternalDivergence divergence, CancellationToken ct)
    {
        var detail = stream.Length == 0 ? divergence.Detail : $"{divergence.Detail} Stream {stream}.";
        var (_, isNew) = await ops.DetectAsync(tenant, OpsKind(divergence.Kind), divergence.Reference, detail, ct);
        return isNew ? 1 : 0;
    }
}
