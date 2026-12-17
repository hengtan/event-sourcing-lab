using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

/// <summary>
/// The journals the Idempotency-Key of the request now running already posted, in this attempt or in an earlier one that died before it
/// answered. The durable key record takes each reference inside the journal's own transaction, so a reference listed here is money this
/// very key moved. Outside a keyed request, and wherever the book does not record journals on the key, nothing is listed.
/// </summary>
public interface IKeyJournals
{
    Task<bool> PostedAsync(string reference, CancellationToken ct);
}

/// <summary>The answer when no key record exists: the in-memory mode, and every caller that is not a keyed request.</summary>
public sealed class NoKeyJournals : IKeyJournals
{
    public static readonly NoKeyJournals Instance = new();

    private NoKeyJournals()
    {
    }

    public Task<bool> PostedAsync(string reference, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// One keyed write to an aggregate, described by what it leaves behind: the events that record it and, when it moves money under a single
/// reference, that reference. A write that may move money under one of several references lists them all. A write that takes several events, like an opening, lists them all, and its answer is the aggregate after the
/// last of them.
/// </summary>
public sealed record KeyedStep(string Category, Func<StoredEvent, bool> Records, params Func<Guid, string>[] Journals)
{
    /// <summary>
    /// Whether the write that left this event moved money under <see cref="Journals"/>. Only then is a journal the key posted proof that
    /// the write is the key's own. A write that moved nothing leaves the reference free for another request's journal, which proves nothing.
    /// </summary>
    public Func<StoredEvent, bool> MovedMoney { get; init; } = _ => true;
}

/// <summary>
/// Every keyed write of the ledger's aggregates. A capture is its event with its amount, so the same key asking for another amount never
/// finds it. A release also counts the expiry the worker may have recorded over the release's own journal, since both return the same lines.
/// Opening or advancing a term deposit is the whole drive to Active, and it names the journal that locks the principal and the outcome that
/// pays the reward. A cancellation names the outcome, which is where it refunds the principal, and that proof counts only for a cancellation of a funded
/// deposit: one that cancelled an opened deposit posted nothing, and the lock refund another request later returns under the outcome is not its money. A payout is driven
/// by requests only as far as the bank's answer to the call that submitted it: a settlement or a failure counts when a request recorded
/// it, and never when a bank event did, because those keep moving the payout long after the request answered.
/// </summary>
public static class KeyedSteps
{
    public static readonly KeyedStep AuthorizeCard = new(ServiceCollectionExtensions.CardCategory, e => e.Data is CardAuthorized, Books.CardAuthorizeReference);

    public static KeyedStep CaptureCard(long amount) =>
        new(ServiceCollectionExtensions.CardCategory, e => e.Data is CardCaptured captured && captured.CapturedAmount == amount, Books.CardCloseReference);

    public static readonly KeyedStep ReverseCard = new(ServiceCollectionExtensions.CardCategory, e => e.Data is CardReversed, Books.CardCloseReference);

    public static readonly KeyedStep SettleCard = new(ServiceCollectionExtensions.CardCategory, e => e.Data is CardSettled, Books.CardSettleReference);

    public static readonly KeyedStep RefundCard = new(ServiceCollectionExtensions.CardCategory, e => e.Data is CardRefunded, Books.CardRefundReference);

    public static readonly KeyedStep PlaceFundHold = new(ServiceCollectionExtensions.FundHoldCategory, e => e.Data is FundHoldPlaced, Books.PlaceReference);

    public static KeyedStep CaptureFundHold(long amount) =>
        new(ServiceCollectionExtensions.FundHoldCategory, e => e.Data is FundHoldCaptured captured && captured.CapturedAmount == amount, Books.CloseReference);

    public static readonly KeyedStep ReleaseFundHold =
        new(ServiceCollectionExtensions.FundHoldCategory, e => e.Data is FundHoldReleased or FundHoldExpired, Books.CloseReference);

    public static readonly KeyedStep OpenDeposit = new(
        ServiceCollectionExtensions.DepositCategory, e => e.Data is TermDepositOpened or TermDepositFunded or TermDepositActivated, Books.DepositFundReference, Books.DepositOutcomeReference);

    public static readonly KeyedStep AdvanceDeposit =
        new(ServiceCollectionExtensions.DepositCategory, e => e.Data is TermDepositFunded or TermDepositActivated, Books.DepositFundReference, Books.DepositOutcomeReference);

    public static readonly KeyedStep RedeemDeposit = new(ServiceCollectionExtensions.DepositCategory, e => e.Data is TermDepositRedeemed, Books.DepositReleaseReference);

    public static readonly KeyedStep CancelDeposit = new(ServiceCollectionExtensions.DepositCategory, e => e.Data is TermDepositCancelled, Books.DepositOutcomeReference)
    {
        MovedMoney = e => e.Data is TermDepositCancelled { WasFunded: true },
    };

    public static readonly KeyedStep RequestPayout = new(ServiceCollectionExtensions.PayoutCategory, e => e.Data is PayoutRequested or PayoutSubmitted || ClosedByARequest(e));

    public static readonly KeyedStep AdvancePayout = new(ServiceCollectionExtensions.PayoutCategory, e => e.Data is PayoutSubmitted || ClosedByARequest(e));

    private static bool ClosedByARequest(StoredEvent e) => e.Data is PayoutSettled or PayoutFailed && e.Metadata.CausationId is not null;
}

/// <summary>
/// Finds what a keyed write already left in its aggregate's stream. The write is the key's own when one of its events carries the key as
/// its cause, or when the key posted the journal it stands for: another request may have written the event from the book after the key's
/// process died. A command that is refused asks here first. If its own effect is already in the stream, the refusal is only the echo of an
/// attempt that never answered, and the answer is the success that attempt owed. Routes answer with the aggregate as that write left it,
/// so the first answer and a retry after a crash are the same bytes whatever happened to the aggregate in between. See docs/LEDGER.md.
/// </summary>
public sealed class KeyedEffects(IEventStore events, IKeyJournals journals)
{
    /// <summary>
    /// The stream up to the last event of this key's write, or null when the key took no part in it. A write of several events that another
    /// request finished still ends at its last event, which is where the key's own run would have left the aggregate.
    /// <paramref name="posted"/> says the book inserted this very attempt's journal, which is the same proof as the durable record for an
    /// attempt that is still running. A <see cref="PostOutcome.Duplicate"/> never sets it, since those lines may be another request's.
    /// </summary>
    public async Task<IReadOnlyList<IDomainEvent>?> HistoryAsync(KeyedStep step, Guid id, string key, CancellationToken ct, bool posted = false)
    {
        var stream = await events.ReadStreamAsync(StreamId.For(step.Category, id), 0, ct);
        var last = LastIndex(stream, step.Records);
        if (last < 0)
        {
            return null;
        }

        var own = stream.Any(e => step.Records(e) && e.Metadata.CausationId == key)
            || (step.Journals.Length > 0 && step.MovedMoney(stream[last]) && (posted || await AnyPostedAsync(step, id, ct)));
        return own ? [.. stream.Take(last + 1).Select(e => e.Data)] : null;
    }

    public async Task<bool> AppliedAsync(KeyedStep step, Guid id, string key, CancellationToken ct, bool posted = false) =>
        await HistoryAsync(step, id, key, ct, posted) is not null;

    /// <summary>A refusal stays a refusal unless the stream already holds what this key's write asked for; then it was applied, once, and the answer is success.</summary>
    public async Task<Result> OrAppliedAsync(Result result, KeyedStep step, Guid id, string key, CancellationToken ct) =>
        result.IsFailure && await AppliedAsync(step, id, key, ct) ? Result.Success() : result;

    private async Task<bool> AnyPostedAsync(KeyedStep step, Guid id, CancellationToken ct)
    {
        foreach (var reference in step.Journals)
        {
            if (await journals.PostedAsync(reference(id), ct))
            {
                return true;
            }
        }

        return false;
    }

    private static int LastIndex(IReadOnlyList<StoredEvent> stream, Func<StoredEvent, bool> wanted)
    {
        for (var index = stream.Count - 1; index >= 0; index--)
        {
            if (wanted(stream[index]))
            {
                return index;
            }
        }

        return -1;
    }
}
