using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;

namespace Lab.Ledger.Tests.Model;

/// <summary>Thrown when the Ledger and the model disagree. The message carries what differed and every step that ran, resolved, with what the Ledger answered.</summary>
public sealed class ModelDivergenceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>How much a property run exercised, across every sequence it ran, shrinking included. The nightly job publishes it.</summary>
public sealed class RunStats
{
    private readonly ConcurrentDictionary<string, long[]> _kinds = new(StringComparer.Ordinal);
    private long _sequences;
    private long _steps;

    public long Sequences => Interlocked.Read(ref _sequences);

    public long Steps => Interlocked.Read(ref _steps);

    public IReadOnlyDictionary<string, (long Ok, long Refused)> Kinds =>
        _kinds.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(k => k.Key, k => (Interlocked.Read(ref k.Value[0]), Interlocked.Read(ref k.Value[1])), StringComparer.Ordinal);

    public void Sequence() => Interlocked.Increment(ref _sequences);

    public void Step(string kind, bool ok)
    {
        Interlocked.Increment(ref _steps);
        Interlocked.Increment(ref _kinds.GetOrAdd(kind, _ => new long[2])[ok ? 0 : 1]);
    }
}

/// <summary>The lists a slot points into: cards, holds and payouts in the order they were created, and the commands sent with a key.</summary>
public enum SlotList
{
    Card,
    Hold,
    Payout,
    Sent,
}

/// <summary>
/// What each step of a run acted on. Every entry of a slot list remembers the step that added it, and every slot a step used remembers the
/// entry it resolved to, so a step can be removed from the sequence while the later slots are renumbered to keep pointing at the same thing.
/// </summary>
public sealed class Resolution
{
    private readonly Dictionary<SlotList, List<int>> _creators = Enum.GetValues<SlotList>().ToDictionary(list => list, _ => new List<int>());
    private readonly Dictionary<(int Step, int Racer), (SlotList List, int Position)> _targets = [];

    internal void Created(SlotList list, int step, int count)
    {
        for (var i = 0; i < count; i++)
        {
            _creators[list].Add(step);
        }
    }

    internal void Targeted(int step, int racer, SlotList list, int position) => _targets[(step, racer)] = (list, position);

    /// <summary>
    /// The slot that keeps pointing at the same entry once the step at <paramref name="removed"/> is gone, or null when the slot did not
    /// resolve, or resolved to something the removed step created.
    /// </summary>
    public int? SlotWithout(int removed, int step, int racer)
    {
        if (!_targets.TryGetValue((step, racer), out var target) || _creators[target.List][target.Position] == removed)
        {
            return null;
        }

        return target.Position - _creators[target.List].Take(target.Position).Count(creator => creator == removed);
    }

    /// <summary>For a step that repeated a sent command: the step that sent it first, and which of that step's keyed commands it was.</summary>
    public (int Step, int Offset)? Repeated(int step)
    {
        if (!_targets.TryGetValue((step, 0), out var target) || target.List != SlotList.Sent)
        {
            return null;
        }

        var sent = _creators[SlotList.Sent];
        return (sent[target.Position], target.Position - sent.IndexOf(sent[target.Position]));
    }
}

/// <summary>
/// Runs one generated sequence against a fresh Ledger and the model side by side. After every step the answers must agree, every balance of
/// both tenants must equal the model's, the trial balance must close at zero in each currency, each tenant must have exactly the journals the
/// model expects with no reference posted twice, and every card, hold and payout must be in the model's state. A race passes when the
/// Ledger ended where one of the two serial orders of its racers ends. After the last step the whole book is read back and checked again.
/// </summary>
public sealed class ModelRun
{
    private readonly LedgerWorld _world;
    private readonly RunStats _stats;
    private readonly List<Step> _sent = [];
    private readonly List<string> _trace = [];
    private readonly Resolution _resolution;
    private LedgerModel _model = new(Harness.Start);

    private ModelRun(LedgerWorld world, RunStats stats, Resolution resolution)
    {
        _world = world;
        _stats = stats;
        _resolution = resolution;
    }

    /// <summary>Runs the sequence and throws <see cref="ModelDivergenceException"/> at the first disagreement. <paramref name="resolution"/>, when given, records what each step acted on.</summary>
    public static async Task CheckAsync(
        BookKind kind, IReadOnlyList<LedgerOp> ops, RunStats stats, Func<IJournalStore, IJournalStore>? fault = null, Resolution? resolution = null)
    {
        stats.Sequence();
        await using var world = await LedgerWorld.StartAsync(kind, fault);
        var run = new ModelRun(world, stats, resolution ?? new Resolution());
        for (var i = 0; i < ops.Count; i++)
        {
            await run.ExecuteAsync(i + 1, ops[i]);
        }

        await run.VerifyWholeBookAsync();
    }

    private async Task ExecuteAsync(int number, LedgerOp op)
    {
        var before = Counts();
        try
        {
            await DispatchAsync(number, op);
        }
        finally
        {
            var after = Counts();
            foreach (var list in Enum.GetValues<SlotList>())
            {
                _resolution.Created(list, number - 1, after[(int)list] - before[(int)list]);
            }
        }
    }

    private int[] Counts() => [_model.Cards.Count, _model.Holds.Count, _model.Payouts.Count, _sent.Count];

    private void Target(int number, int racer, Step step)
    {
        (SlotList List, int Position)? target = step switch
        {
            CaptureCardStep s => (SlotList.Card, s.Card),
            SettleCardStep s => (SlotList.Card, s.Card),
            ReverseCardStep s => (SlotList.Card, s.Card),
            RefundCardStep s => (SlotList.Card, s.Card),
            CaptureHoldStep s => (SlotList.Hold, s.Hold),
            ReleaseHoldStep s => (SlotList.Hold, s.Hold),
            BankEventStep s => (SlotList.Payout, s.Payout),
            _ => null,
        };
        if (target is { } t)
        {
            _resolution.Targeted(number - 1, racer, t.List, t.Position);
        }
    }

    private async Task DispatchAsync(int number, LedgerOp op)
    {
        switch (op)
        {
            case AdvanceTimeOp advance:
                _world.Time.Advance(TimeSpan.FromMinutes(advance.Minutes));
                _model.Advance(TimeSpan.FromMinutes(advance.Minutes));
                Note(number, op.ToString(), "ok");
                _stats.Step("AdvanceTime", true);
                break;
            case RestartOp:
                _world.Restart();
                _model.Restart();
                Note(number, op.ToString(), "ok");
                _stats.Step("Restart", true);
                break;
            case RepeatOp repeat when _sent.Count > 0:
                _resolution.Targeted(number - 1, 0, SlotList.Sent, repeat.Sent % _sent.Count);
                var again = _sent[repeat.Sent % _sent.Count];
                await SingleAsync(number, again, $"repeat {Describe(again)}");
                _stats.Step("Repeat", true);
                return;
            case RaceOp race when Resolve(race.First, $"k{number}a") is { } first && Resolve(race.Second, $"k{number}b") is { } second:
                Target(number, 0, first);
                Target(number, 1, second);
                await RaceAsync(number, first, second);
                return;
            case not (RepeatOp or RaceOp) when Resolve(op, $"k{number}") is { } step:
                Target(number, 0, step);
                await SingleAsync(number, step, Describe(step));
                if (step.IdempotencyKey is not null)
                {
                    _sent.Add(step);
                }

                return;
            default:
                Note(number, op.ToString(), "skipped, nothing to act on");
                return;
        }

        await VerifyAsync(number);
    }

    private async Task SingleAsync(int number, Step step, string description)
    {
        var expected = _model.Send(step);
        var observed = await SendAsync(number, step, description);
        Note(number, description, observed.Created is { } id ? $"{observed.Detail}, {Named(id)}" : observed.Detail);
        _stats.Step(step.Kind, observed.Ok);
        if (observed.Outcome != expected)
        {
            throw Divergence(number, $"the Ledger answered {Show(observed)} but the model expects {Show(expected)}");
        }

        if (observed.Created is { } created && created != CreatedId(step))
        {
            throw Divergence(number, $"the Ledger returned id {created} but the key derives {CreatedId(step)}");
        }

        await VerifyAsync(number);
    }

    /// <summary>
    /// Both serial orders are run on copies of the model. The race passes when the answers match one order and the Ledger, read once, matches
    /// that order's balances, journals and states; that copy becomes the model from here on.
    /// </summary>
    private async Task RaceAsync(int number, Step first, Step second)
    {
        var description = $"race [{Describe(first)}] against [{Describe(second)}]";
        (Observed First, Observed Second) observed;
        try
        {
            observed = await _world.RaceAsync(first, second, _model);
        }
        catch (Exception e) when (e is not ModelDivergenceException)
        {
            throw Divergence(number, $"{description} threw {e.GetType().Name}: {e.Message}", e);
        }

        Note(number, description, $"{observed.First.Detail} / {observed.Second.Detail}");
        _stats.Step($"Race{first.Kind}", observed.First.Ok);
        _stats.Step($"Race{second.Kind}", observed.Second.Ok);
        var snapshot = await ReadAsync();
        var reasons = new List<string>();
        foreach (var (order, firstGoesFirst) in new[] { ("first then second", true), ("second then first", false) })
        {
            var candidate = _model.Clone();
            Outcome a, b;
            if (firstGoesFirst)
            {
                a = candidate.Send(first);
                b = candidate.Send(second);
            }
            else
            {
                b = candidate.Send(second);
                a = candidate.Send(first);
            }

            if (a != observed.First.Outcome || b != observed.Second.Outcome)
            {
                reasons.Add($"{order}: the model answers {Show(a)} / {Show(b)}, the Ledger answered {Show(observed.First)} / {Show(observed.Second)}");
                continue;
            }

            var differences = await DifferencesAsync(candidate, snapshot);
            if (differences.Count == 0)
            {
                _model = candidate;
                _sent.AddRange(new[] { first, second }.Where(step => step.IdempotencyKey is not null));
                return;
            }

            reasons.Add($"{order}: {string.Join("; ", differences)}");
        }

        throw Divergence(number, $"the race matches neither serial order.{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", reasons)}");
    }

    private async Task<Observed> SendAsync(int number, Step step, string description)
    {
        try
        {
            return await _world.SendAsync(step, _model);
        }
        catch (Exception e)
        {
            Note(number, description, $"threw {e.GetType().Name}");
            throw Divergence(number, $"{description} threw {e.GetType().Name}: {e.Message}", e);
        }
    }

    private Step? Resolve(LedgerOp op, string key) => op switch
    {
        FundOp o => new FundStep(o.Wallet, o.Amount, key),
        AuthorizeOp o => new AuthorizeStep(o.Wallet, o.Amount, Universe.Merchants[o.Merchant], key),
        CaptureCardOp o when _model.Cards.Count > 0 => CaptureCard(o, key),
        SettleCardOp o when _model.Cards.Count > 0 => new SettleCardStep(o.Card % _model.Cards.Count, key),
        ReverseCardOp o when _model.Cards.Count > 0 => new ReverseCardStep(o.Card % _model.Cards.Count, key),
        RefundCardOp o when _model.Cards.Count > 0 => new RefundCardStep(o.Card % _model.Cards.Count, key),
        PlaceHoldOp o => new PlaceHoldStep(o.Wallet, o.Amount, Universe.Merchants[o.Merchant], o.ExpiresInMinutes * 60, key),
        CaptureHoldOp o when _model.Holds.Count > 0 => CaptureHold(o, key),
        ReleaseHoldOp o when _model.Holds.Count > 0 => new ReleaseHoldStep(o.Hold % _model.Holds.Count, key),
        PayoutOp o => new PayoutStep(o.Wallet, o.Amount, key),
        BankEventOp o when _model.Payouts.Count > 0 => BankEvent(o, key),
        ExpireOp => new ExpireStep(),
        _ => null,
    };

    private CaptureCardStep CaptureCard(CaptureCardOp o, string key)
    {
        var slot = o.Card % _model.Cards.Count;
        var authorized = _model.Cards[slot].Authorized;
        return new CaptureCardStep(slot, Math.Max(1, authorized * o.Percent / 100), o.OverCapture ? CardPolicy.NetworkOverCaptureBasisPoints : 0, key);
    }

    private CaptureHoldStep CaptureHold(CaptureHoldOp o, string key)
    {
        var slot = o.Hold % _model.Holds.Count;
        return new CaptureHoldStep(slot, Math.Max(1, _model.Holds[slot].Amount * o.Percent / 100), key);
    }

    private BankEventStep BankEvent(BankEventOp o, string key)
    {
        var slot = o.Payout % _model.Payouts.Count;
        return new BankEventStep(slot, o.Outcome, _model.Payouts[slot].Amount + (o.WrongAmount ? 1 : 0), key);
    }

    private string Named(Guid id) =>
        _model.Cards.FindIndex(c => c.Id == id) is >= 0 and var card ? $"card {card}"
        : _model.Holds.FindIndex(h => h.Id == id) is >= 0 and var hold ? $"hold {hold}"
        : _model.Payouts.FindIndex(p => p.Id == id) is >= 0 and var payout ? $"payout {payout}"
        : $"unknown id {id}";

    private static Guid CreatedId(Step step) => step switch
    {
        AuthorizeStep s => LedgerModel.CardId(s.Wallet, s.Key),
        PlaceHoldStep s => LedgerModel.HoldId(s.Wallet, s.Key),
        PayoutStep s => LedgerModel.PayoutId(s.Wallet, s.Key),
        _ => Guid.Empty,
    };

    private sealed record Snapshot(IReadOnlyDictionary<string, IReadOnlyDictionary<string, long>> Balances, IReadOnlyDictionary<string, int> Posted, IReadOnlyList<string> PostedTwice);

    private async Task<Snapshot> ReadAsync()
    {
        var balances = new Dictionary<string, IReadOnlyDictionary<string, long>>(StringComparer.Ordinal);
        var posted = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tenant in Universe.Tenants)
        {
            balances[tenant] = await _world.Book.BalancesAsync(tenant, default);
            posted[tenant] = _world.Observer.Posted(tenant);
        }

        return new Snapshot(balances, posted, _world.Observer.PostedTwice());
    }

    private async Task VerifyAsync(int number)
    {
        var differences = await DifferencesAsync(_model, await ReadAsync());
        if (differences.Count > 0)
        {
            throw Divergence(number, string.Join(Environment.NewLine + "  ", differences));
        }
    }

    private async Task<List<string>> DifferencesAsync(LedgerModel model, Snapshot book)
    {
        var differences = new List<string>();
        foreach (var tenant in Universe.Tenants)
        {
            var actual = book.Balances[tenant].Where(b => b.Value != 0).ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal);
            var expected = model.Balances(tenant);
            foreach (var account in actual.Keys.Union(expected.Keys).Order(StringComparer.Ordinal))
            {
                if (actual.GetValueOrDefault(account) != expected.GetValueOrDefault(account))
                {
                    differences.Add($"{account} is {Universe.Money(actual.GetValueOrDefault(account))} in the book, {Universe.Money(expected.GetValueOrDefault(account))} in the model");
                }
            }

            foreach (var currency in actual.GroupBy(b => b.Key.Split(':')[^1]).Where(g => g.Sum(b => b.Value) != 0))
            {
                differences.Add($"the trial balance of {tenant} in {currency.Key} is {Universe.Money(currency.Sum(b => b.Value))}, not zero");
            }

            foreach (var overdrawn in actual.Where(b => AccountCode.MustStayNonNegative(b.Key) && b.Value < 0))
            {
                differences.Add($"{overdrawn.Key} is negative: {Universe.Money(overdrawn.Value)}");
            }

            if (book.Posted[tenant] != model.Journals(tenant))
            {
                differences.Add($"{tenant} has {book.Posted[tenant]} journals in the book, the model expects {model.Journals(tenant)}");
            }
        }

        differences.AddRange(book.PostedTwice.Select(reference => $"the reference {reference} was posted twice"));
        await foreach (var difference in StateDifferencesAsync(model))
        {
            differences.Add(difference);
        }

        return differences;
    }

    private async IAsyncEnumerable<string> StateDifferencesAsync(LedgerModel model)
    {
        for (var i = 0; i < model.Cards.Count; i++)
        {
            var expected = model.Cards[i];
            var card = await _world.LoadAsync<CardPayment>(expected.Id);
            if (card is null || card.Status != expected.Status || card.Captured != expected.Captured)
            {
                yield return $"card {i} is {card?.Status.ToString() ?? "missing"} with {Universe.Money(card?.Captured ?? 0)} captured, the model has it {expected.Status} with {Universe.Money(expected.Captured)}";
            }
        }

        for (var i = 0; i < model.Holds.Count; i++)
        {
            var expected = model.Holds[i];
            var hold = await _world.LoadAsync<FundHold>(expected.Id);
            if (hold is null || hold.Status != expected.Status || hold.Captured != expected.Captured)
            {
                yield return $"hold {i} is {hold?.Status.ToString() ?? "missing"} with {Universe.Money(hold?.Captured ?? 0)} captured, the model has it {expected.Status} with {Universe.Money(expected.Captured)}";
            }
        }

        for (var i = 0; i < model.Payouts.Count; i++)
        {
            var expected = model.Payouts[i];
            var payout = await _world.LoadAsync<Payout>(expected.Id);
            if (payout is null || payout.Status != expected.Status)
            {
                yield return $"payout {i} is {payout?.Status.ToString() ?? "missing"}, the model has it {expected.Status}";
            }
        }
    }

    /// <summary>
    /// Reads every journal back through the store: each one adds up to zero, no reference appears twice, each tenant has the journals the model
    /// expects, and every stored balance equals the sum of the postings on that account.
    /// </summary>
    private async Task VerifyWholeBookAsync()
    {
        var differences = new List<string>();
        foreach (var tenant in Universe.Tenants)
        {
            var stored = await _world.Book.BalancesAsync(tenant, default);
            var journals = new Dictionary<Guid, Journal>();
            foreach (var account in stored.Keys)
            {
                foreach (var journal in await _world.Book.JournalsAsync(account, default))
                {
                    journals.TryAdd(journal.Id, journal);
                }
            }

            differences.AddRange(journals.Values.Where(j => j.Postings.Sum(p => p.Amount) != 0).Select(j => $"journal {j.Reference} does not add up to zero"));
            differences.AddRange(journals.Values.GroupBy(j => j.Reference).Where(g => g.Count() > 1).Select(g => $"the reference {g.Key} is in the book {g.Count()} times"));
            if (journals.Count != _model.Journals(tenant))
            {
                differences.Add($"{tenant} has {journals.Count} journals when read back, the model expects {_model.Journals(tenant)}");
            }

            var fromPostings = journals.Values.SelectMany(j => j.Postings).GroupBy(p => p.Account).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount), StringComparer.Ordinal);
            foreach (var (account, balance) in stored)
            {
                if (fromPostings.GetValueOrDefault(account) != balance)
                {
                    differences.Add($"{account} stores {Universe.Money(balance)} but its postings add up to {Universe.Money(fromPostings.GetValueOrDefault(account))}");
                }
            }
        }

        if (differences.Count > 0)
        {
            throw Divergence(_trace.Count, "reading the whole book back: " + string.Join(Environment.NewLine + "  ", differences));
        }
    }

    private static string Show(Outcome outcome) => outcome.Ok ? outcome.Expired > 0 ? $"ok, {outcome.Expired} expired" : "ok" : "refused";

    private static string Show(Observed observed) => observed.Ok ? observed.Expired > 0 ? $"ok, {observed.Expired} expired" : "ok" : $"refused ({observed.Detail})";

    private static string Describe(Step step) => step switch
    {
        FundStep s => $"fund {s.Wallet} {Universe.Money(s.Amount)}",
        AuthorizeStep s => $"authorize {s.Wallet} {Universe.Money(s.Amount)} at {s.Merchant}",
        CaptureCardStep s => $"capture card {s.Card} for {Universe.Money(s.Amount)}{(s.OverCaptureBasisPoints > 0 ? " with tolerance" : string.Empty)}",
        SettleCardStep s => $"settle card {s.Card}",
        ReverseCardStep s => $"reverse card {s.Card}",
        RefundCardStep s => $"refund card {s.Card}",
        PlaceHoldStep s => $"hold {s.Wallet} {Universe.Money(s.Amount)} at {s.Merchant} for {s.ExpiresInSeconds / 60} min",
        CaptureHoldStep s => $"capture hold {s.Hold} for {Universe.Money(s.Amount)}",
        ReleaseHoldStep s => $"release hold {s.Hold}",
        PayoutStep s => $"payout {s.Wallet} {Universe.Money(s.Amount)}",
        BankEventStep s => $"bank says payout {s.Payout} {s.Outcome.ToString().ToLowerInvariant()} for {Universe.Money(s.Amount)}",
        ExpireStep => "run the expiry worker",
        _ => step.ToString(),
    } + (step.IdempotencyKey is { } key ? $" (key {key})" : string.Empty);

    private void Note(int number, string description, string answer) =>
        _trace.Add(string.Create(CultureInfo.InvariantCulture, $"{number,3}. {description}: {answer}"));

    private ModelDivergenceException Divergence(int number, string what, Exception? inner = null)
    {
        var message = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"After step {number} the Ledger and the model disagree:")
            .AppendLine(CultureInfo.InvariantCulture, $"  {what}")
            .AppendLine("Steps as they ran:")
            .AppendJoin(Environment.NewLine, _trace);
        return new ModelDivergenceException(message.ToString(), inner);
    }
}
