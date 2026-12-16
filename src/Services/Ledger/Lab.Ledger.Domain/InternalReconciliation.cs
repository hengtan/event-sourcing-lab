namespace Lab.Ledger.Domain;

/// <summary>How the book in Postgres and an aggregate's stream in the event store can disagree about one journal.</summary>
public enum InternalDivergenceKind
{
    /// <summary>The book holds a journal that no event of the aggregate stands for, as when a process died between the post and the append.</summary>
    JournalWithoutEvent,

    /// <summary>An event says money moved and the book has no journal for it. The write path never leaves one behind, so it is a damaged book or a restore.</summary>
    EventWithoutJournal,

    /// <summary>Both sides have the step and disagree on how much moved.</summary>
    AmountMismatch,

    /// <summary>Both sides have the step and disagree on which step it was, such as a capture in the stream and a reversal in the book.</summary>
    StateMismatch,
}

/// <summary>
/// One journal as one side sees it. <see cref="Reference"/> is the canonical reference the step books under, <see cref="Transition"/> names
/// the step (capture, reverse, reward, refund) and <see cref="AmountMinor"/> is the amount that step moved. On the book side
/// <see cref="BookedAs"/> is the reference actually in the book, which differs from the canonical one for a legacy reference, and
/// <see cref="At"/> is when it was posted.
/// </summary>
public sealed record JournalClaim(string Reference, string Transition, long AmountMinor, DateTimeOffset? At = null, string? BookedAs = null);

public sealed record InternalDivergence(
    InternalDivergenceKind Kind, string Reference, string Detail, long? BookMinor, long? StreamMinor, DateTimeOffset? JournalAt);

/// <summary>
/// Compares what an aggregate's stream says the book must hold with what the book holds. Pure, like <see cref="Reconciler"/>, so every kind
/// of divergence can be tested without a database or an event store.
/// </summary>
public static class InternalReconciler
{
    public static IReadOnlyList<InternalDivergence> Compare(IEnumerable<JournalClaim> stream, IEnumerable<JournalClaim> book)
    {
        var expected = new Dictionary<string, JournalClaim>(StringComparer.Ordinal);
        foreach (var claim in stream)
        {
            expected.TryAdd(claim.Reference, claim);
        }

        var found = new List<InternalDivergence>();
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var booked in book.OrderBy(b => b.At).ThenBy(b => b.BookedAs ?? b.Reference, StringComparer.Ordinal))
        {
            var subject = booked.BookedAs ?? booked.Reference;
            if (!expected.TryGetValue(booked.Reference, out var wanted) || !matched.Add(booked.Reference))
            {
                found.Add(new InternalDivergence(InternalDivergenceKind.JournalWithoutEvent, subject,
                    $"The book holds {subject} for {booked.AmountMinor} and no event of the aggregate stands for it.", booked.AmountMinor, null, booked.At));
                continue;
            }

            if (!string.Equals(wanted.Transition, booked.Transition, StringComparison.Ordinal))
            {
                found.Add(new InternalDivergence(InternalDivergenceKind.StateMismatch, subject,
                    $"The stream records a {wanted.Transition} and the book holds a {booked.Transition} under {subject}.", booked.AmountMinor, wanted.AmountMinor, booked.At));
            }
            else if (wanted.AmountMinor != booked.AmountMinor)
            {
                found.Add(new InternalDivergence(InternalDivergenceKind.AmountMismatch, subject,
                    $"The stream records a {wanted.Transition} of {wanted.AmountMinor} and the book holds {booked.AmountMinor} under {subject}.", booked.AmountMinor, wanted.AmountMinor, booked.At));
            }
        }

        foreach (var (reference, wanted) in expected.Where(e => !matched.Contains(e.Key)).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            found.Add(new InternalDivergence(InternalDivergenceKind.EventWithoutJournal, reference,
                $"The stream records a {wanted.Transition} of {wanted.AmountMinor} and the book has no {reference}.", null, wanted.AmountMinor, null));
        }

        return found;
    }
}
