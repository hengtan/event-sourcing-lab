using System.Collections.Concurrent;
using CsCheck;
using Lab.Ledger.Application;

namespace Lab.Ledger.Tests.Model;

/// <summary>
/// A property run that failed. The message starts with CsCheck's report (the seed that replays the smallest sequence it found, and that
/// sequence) and goes on with the same failure after every step it does not need was removed, with the steps as they ran.
/// </summary>
public sealed class PropertyFailedException(string message, IReadOnlyList<LedgerOp> minimal, Exception inner) : Exception(message, inner)
{
    public IReadOnlyList<LedgerOp> Minimal { get; } = minimal;
}

public static class PropertyCheck
{
    /// <summary>How many of the shortest failing sequences are minimized. The minimizer is greedy and can stop in a local minimum, so the smallest of a few is kept.</summary>
    public const int Candidates = 5;

    /// <summary>
    /// Samples sequences with CsCheck, which shrinks a failure by searching for smaller sequences that still fail. Its search is random, so
    /// the smallest failing sequence it found is then cut down step by step: each step is dropped in turn, with the later slots renumbered to
    /// keep pointing at the same card, hold, payout or command, or with its amount added to an earlier step of the same kind on the same
    /// wallet, and stays out when the rest still fails. Then each step is replaced by a
    /// simpler form when the failure survives it (a race by one racer, a repeat by the command it repeated, a slot by a lower one), and both
    /// passes repeat until nothing changes. The shortest few failing sequences go through this and the smallest result is reported: a
    /// counterexample where every step matters.
    /// </summary>
    public static async Task SampleAsync(
        BookKind book, ModelProfile profile, RunStats stats, Action<string>? writeLine = null, Func<IJournalStore, IJournalStore>? fault = null)
    {
        var failing = new ConcurrentBag<(LedgerOp[] Ops, Exception Failure)>();
        try
        {
            await LedgerGen.Sequence.SampleAsync(
                async ops =>
                {
                    try
                    {
                        await ModelRun.CheckAsync(book, ops, stats, fault);
                    }
                    catch (Exception failure)
                    {
                        failing.Add((ops, failure));
                        throw;
                    }
                },
                writeLine, iter: profile.Iterations, time: profile.Seconds, threads: profile.Threads, print: LedgerGen.Print);
        }
        catch (Exception e) when (!failing.IsEmpty)
        {
            (IReadOnlyList<LedgerOp> Ops, Exception Failure)? best = null;
            var tried = 0;
            foreach (var (ops, _) in failing.DistinctBy(f => LedgerGen.Print(f.Ops)).OrderBy(f => f.Ops.Length))
            {
                if (tried == Candidates)
                {
                    break;
                }

                if (await MinimizeAsync(book, ops, fault) is { } minimal)
                {
                    tried++;
                    best = best is { } known && known.Ops.Count <= minimal.Ops.Count ? known : minimal;
                }
            }

            if (best is var (smallest, failure))
            {
                var message = $"{e.Message}{Environment.NewLine}{Environment.NewLine}The same failure with every step it does not need removed ({smallest.Count} steps):"
                    + $"{Environment.NewLine}{LedgerGen.Print(smallest)}{Environment.NewLine}{Environment.NewLine}{failure.Message}";
                throw new PropertyFailedException(message, smallest, e);
            }

            var first = failing.OrderBy(f => f.Ops.Length).First();
            throw new PropertyFailedException(
                $"{e.Message}{Environment.NewLine}{Environment.NewLine}No failing sequence failed again when it was run on its own, so the failure depends on timing:"
                + $"{Environment.NewLine}{first.Failure.Message}", first.Ops, e);
        }
    }

    /// <summary>Null when the sequence passes when it is run again on its own.</summary>
    public static async Task<(IReadOnlyList<LedgerOp> Ops, Exception Failure)?> MinimizeAsync(
        BookKind book, IReadOnlyList<LedgerOp> ops, Func<IJournalStore, IJournalStore>? fault = null)
    {
        var current = ops.ToList();
        if (await FailureAsync(book, current, fault) is not ({ } failure, var resolution))
        {
            return null;
        }

        var simpler = true;
        while (simpler)
        {
            simpler = false;
            for (var i = current.Count - 1; i >= 0 && current.Count > 1; i--)
            {
                var renumbered = Without(current, i, resolution);
                var plain = current.Where((_, j) => j != i).ToList();
                List<List<LedgerOp>> candidates = renumbered.SequenceEqual(plain) ? [plain] : [renumbered, plain];
                if (MergedInto(current, i) is var (earlier, merged))
                {
                    candidates.Add(renumbered.Select((op, j) => j == earlier ? merged : op).ToList());
                }

                foreach (var candidate in candidates)
                {
                    if (await FailureAsync(book, candidate, fault) is ({ } still, var resolved))
                    {
                        (current, failure, resolution, simpler) = (candidate, still, resolved, true);
                        break;
                    }
                }
            }

            for (var i = 0; i < current.Count; i++)
            {
                foreach (var replacement in Simpler(current, i, resolution))
                {
                    var candidate = current.Select((op, j) => j == i ? replacement : op).ToList();
                    if (await FailureAsync(book, candidate, fault) is ({ } still, var resolved))
                    {
                        (current, failure, resolution, simpler) = (candidate, still, resolved, true);
                        break;
                    }
                }
            }
        }

        return (current, failure);
    }

    /// <summary>
    /// Simpler forms of one step, simplest first: a race becomes either of its racers run alone, a repeat becomes a fresh copy of the command
    /// it repeated, and a slot is lowered.
    /// </summary>
    private static IEnumerable<LedgerOp> Simpler(List<LedgerOp> ops, int i, Resolution resolution)
    {
        var op = ops[i];
        if (op is RaceOp race)
        {
            yield return race.First;
            yield return race.Second;
        }

        if (op is RepeatOp && resolution.Repeated(i) is var (step, offset))
        {
            LedgerOp[] keyed = ops[step] is RaceOp sent ? [.. new[] { sent.First, sent.Second }.Where(o => o is not ExpireOp)] : [ops[step]];
            if (offset < keyed.Length)
            {
                yield return keyed[offset];
            }
        }

        for (var slot = 0; SlotOf(op) is { } at && slot < at; slot++)
        {
            yield return WithSlot(op, slot);
        }
    }

    /// <summary>
    /// When the step at <paramref name="i"/> funds, pays out or holds money from a wallet an earlier step of the same kind already used, that
    /// earlier step carrying both amounts, so two small steps the failure needs together can become one.
    /// </summary>
    private static (int Index, LedgerOp Merged)? MergedInto(List<LedgerOp> ops, int i)
    {
        for (var k = i - 1; k >= 0; k--)
        {
            LedgerOp? merged = (ops[k], ops[i]) switch
            {
                (FundOp a, FundOp b) when a.Wallet == b.Wallet => a with { Amount = a.Amount + b.Amount },
                (PayoutOp a, PayoutOp b) when a.Wallet == b.Wallet => a with { Amount = a.Amount + b.Amount },
                (PlaceHoldOp a, PlaceHoldOp b) when a.Wallet == b.Wallet => a with { Amount = a.Amount + b.Amount },
                _ => null,
            };
            if (merged is not null)
            {
                return (k, merged);
            }
        }

        return null;
    }

    /// <summary>The sequence without the step at <paramref name="removed"/>, every later slot renumbered to point at what it pointed at before.</summary>
    private static List<LedgerOp> Without(IReadOnlyList<LedgerOp> ops, int removed, Resolution resolution)
    {
        LedgerOp Renumber(LedgerOp op, int step, int racer) =>
            resolution.SlotWithout(removed, step, racer) is { } slot ? WithSlot(op, slot) : op;

        return ops
            .Select((op, step) => (op, step))
            .Where(x => x.step != removed)
            .Select(x => x.step < removed ? x.op : x.op switch
            {
                RaceOp race => race with { First = Renumber(race.First, x.step, 0), Second = Renumber(race.Second, x.step, 1) },
                _ => Renumber(x.op, x.step, 0),
            })
            .ToList();
    }

    /// <summary>The card, hold, payout or sent command a step points at. A lower slot reads more simply and often lets an earlier step go.</summary>
    private static int? SlotOf(LedgerOp op) => op switch
    {
        CaptureCardOp o => o.Card,
        SettleCardOp o => o.Card,
        ReverseCardOp o => o.Card,
        RefundCardOp o => o.Card,
        CaptureHoldOp o => o.Hold,
        ReleaseHoldOp o => o.Hold,
        BankEventOp o => o.Payout,
        RepeatOp o => o.Sent,
        RaceOp o => SlotOf(o.First) ?? SlotOf(o.Second),
        _ => null,
    };

    private static LedgerOp WithSlot(LedgerOp op, int slot) => op switch
    {
        CaptureCardOp o => o with { Card = slot },
        SettleCardOp o => o with { Card = slot },
        ReverseCardOp o => o with { Card = slot },
        RefundCardOp o => o with { Card = slot },
        CaptureHoldOp o => o with { Hold = slot },
        ReleaseHoldOp o => o with { Hold = slot },
        BankEventOp o => o with { Payout = slot },
        RepeatOp o => o with { Sent = slot },
        RaceOp o => o with { First = WithSlot(o.First, slot), Second = WithSlot(o.Second, slot) },
        _ => op,
    };

    private static async Task<(Exception? Failure, Resolution Resolution)> FailureAsync(
        BookKind book, IReadOnlyList<LedgerOp> ops, Func<IJournalStore, IJournalStore>? fault)
    {
        var resolution = new Resolution();
        try
        {
            await ModelRun.CheckAsync(book, ops, new RunStats(), fault, resolution);
            return (null, resolution);
        }
        catch (Exception e)
        {
            return (e, resolution);
        }
    }
}
