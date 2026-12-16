using Lab.EventSourcing;
using Lab.Ledger.Domain;

namespace Lab.Ledger.Tests.Model;

/// <summary>A generated op resolved against the cards, holds and payouts that exist, with its own Idempotency-Key. This is what both the model and the Ledger receive.</summary>
public abstract record Step
{
    public string Kind => GetType().Name[..^4];

    /// <summary>The key the step is sent with, or null for the expiry worker, which is not a request and has none.</summary>
    public abstract string? IdempotencyKey { get; }
}

public abstract record KeyedStep(string Key) : Step
{
    public override string? IdempotencyKey => Key;
}

public sealed record FundStep(WalletRef Wallet, long Amount, string Key) : KeyedStep(Key);

public sealed record AuthorizeStep(WalletRef Wallet, long Amount, string Merchant, string Key) : KeyedStep(Key);

public sealed record CaptureCardStep(int Card, long Amount, int OverCaptureBasisPoints, string Key) : KeyedStep(Key);

public sealed record SettleCardStep(int Card, string Key) : KeyedStep(Key);

public sealed record ReverseCardStep(int Card, string Key) : KeyedStep(Key);

public sealed record RefundCardStep(int Card, string Key) : KeyedStep(Key);

public sealed record PlaceHoldStep(WalletRef Wallet, long Amount, string Merchant, int ExpiresInSeconds, string Key) : KeyedStep(Key);

public sealed record CaptureHoldStep(int Hold, long Amount, string Key) : KeyedStep(Key);

public sealed record ReleaseHoldStep(int Hold, string Key) : KeyedStep(Key);

public sealed record PayoutStep(WalletRef Wallet, long Amount, string Key) : KeyedStep(Key);

public sealed record BankEventStep(int Payout, BankOutcome Outcome, long Amount, string Key) : KeyedStep(Key);

public sealed record ExpireStep : Step
{
    public override string? IdempotencyKey => null;
}

/// <summary>What a step answered: success or refusal, and for the expiry worker how many holds it expired.</summary>
public readonly record struct Outcome(bool Ok, int Expired = 0);

public sealed record ModelCard(Guid Id, WalletRef Wallet, long Authorized, string Merchant, CardPaymentStatus Status, long Captured);

public sealed record ModelHold(Guid Id, WalletRef Wallet, long Amount, string Merchant, DateTimeOffset ExpiresAt, FundHoldStatus Status, long Captured);

public sealed record ModelPayout(Guid Id, WalletRef Wallet, long Amount, PayoutStatus Status);

/// <summary>
/// The reference model: what every balance of every tenant and currency must be after each step, written from the product rules alone and
/// without the journals, the executor or the stores. It also says which steps succeed, how many journals each tenant has, and the state
/// of every card, hold and payout. The idempotency cache of the current process is part of it, so a repeated key and a restart are modelled
/// too, and so is the durable memory of which key applied each step on a card or captured or released a hold: that key is answered with
/// its success again after a restart, and no other key is. Nothing here reads the Ledger; the test compares the two after every step.
/// </summary>
public sealed class LedgerModel
{
    private readonly Dictionary<string, long> _balances;
    private readonly Dictionary<string, int> _journals;
    private readonly HashSet<string> _funded;
    private readonly HashSet<string> _cached;
    private readonly HashSet<string> _applied;
    private readonly Dictionary<string, int> _cardByKey;
    private readonly Dictionary<string, int> _holdByKey;
    private readonly Dictionary<string, int> _payoutByKey;

    public LedgerModel(DateTimeOffset now)
    {
        Now = now;
        _balances = new(StringComparer.Ordinal);
        _journals = new(StringComparer.Ordinal);
        _funded = new(StringComparer.Ordinal);
        _cached = new(StringComparer.Ordinal);
        _applied = new(StringComparer.Ordinal);
        _cardByKey = new(StringComparer.Ordinal);
        _holdByKey = new(StringComparer.Ordinal);
        _payoutByKey = new(StringComparer.Ordinal);
    }

    private LedgerModel(LedgerModel other)
    {
        Now = other.Now;
        _balances = new(other._balances, StringComparer.Ordinal);
        _journals = new(other._journals, StringComparer.Ordinal);
        _funded = new(other._funded, StringComparer.Ordinal);
        _cached = new(other._cached, StringComparer.Ordinal);
        _applied = new(other._applied, StringComparer.Ordinal);
        _cardByKey = new(other._cardByKey, StringComparer.Ordinal);
        _holdByKey = new(other._holdByKey, StringComparer.Ordinal);
        _payoutByKey = new(other._payoutByKey, StringComparer.Ordinal);
        Cards.AddRange(other.Cards);
        Holds.AddRange(other.Holds);
        Payouts.AddRange(other.Payouts);
    }

    public DateTimeOffset Now { get; private set; }

    public List<ModelCard> Cards { get; } = [];

    public List<ModelHold> Holds { get; } = [];

    public List<ModelPayout> Payouts { get; } = [];

    public LedgerModel Clone() => new(this);

    public void Advance(TimeSpan by) => Now += by;

    /// <summary>A new process starts with an empty idempotency cache; everything durable stays, the key that applied each step included.</summary>
    public void Restart() => _cached.Clear();

    public int Journals(string tenant) => _journals.GetValueOrDefault(tenant);

    /// <summary>The balances of one tenant that are not zero.</summary>
    public IReadOnlyDictionary<string, long> Balances(string tenant) =>
        _balances.Where(b => b.Value != 0 && b.Key.StartsWith(tenant + ":", StringComparison.Ordinal)).ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal);

    public static Guid CardId(WalletRef wallet, string key) => DerivedId.For("card-payment", wallet.TenantId, key);

    public static Guid HoldId(WalletRef wallet, string key) => DerivedId.For("fund-hold", wallet.TenantId, key);

    public static Guid PayoutId(WalletRef wallet, string key) => DerivedId.For("payout", wallet.TenantId, key);

    /// <summary>
    /// Sends a step through the idempotency layer of the current process: a key that already succeeded in this process answers its first
    /// result again and moves nothing; any other step runs, and a success is remembered under its key. A step that changes the state of a
    /// card or captures or releases a hold is stamped with its key in the stream, so the key that applied it is answered with success again in any
    /// process and moves nothing, while the same step under another key meets the state as it is now and is refused.
    /// </summary>
    public Outcome Send(Step step)
    {
        var scope = step.IdempotencyKey is { } key ? $"{step.Kind}/{key}" : null;
        if (scope is not null && _cached.Contains(scope))
        {
            return new Outcome(true);
        }

        if (scope is not null && _applied.Contains(scope))
        {
            _cached.Add(scope);
            return new Outcome(true);
        }

        var outcome = Apply(step);
        if (outcome.Ok && scope is not null)
        {
            _cached.Add(scope);
            if (step is CaptureCardStep or SettleCardStep or ReverseCardStep or RefundCardStep or CaptureHoldStep or ReleaseHoldStep)
            {
                _applied.Add(scope);
            }
        }

        return outcome;
    }

    private Outcome Apply(Step step) => step switch
    {
        FundStep s => Fund(s),
        AuthorizeStep s => Authorize(s),
        CaptureCardStep s => CaptureCard(s),
        SettleCardStep s => SettleCard(s),
        ReverseCardStep s => ReverseCard(s),
        RefundCardStep s => RefundCard(s),
        PlaceHoldStep s => PlaceHold(s),
        CaptureHoldStep s => CaptureHold(s),
        ReleaseHoldStep s => ReleaseHold(s),
        PayoutStep s => Payout(s),
        BankEventStep s => BankEvent(s),
        ExpireStep => Expire(),
        _ => throw new InvalidOperationException($"The model does not know the step {step}."),
    };

    private Outcome Fund(FundStep s)
    {
        if (!_funded.Add($"{s.Wallet.TenantId}/{s.Key}"))
        {
            return new Outcome(true);
        }

        Journal(s.Wallet.TenantId, (Wallet(s.Wallet), s.Amount), (Clearing(s.Wallet), -s.Amount));
        return new Outcome(true);
    }

    private Outcome Authorize(AuthorizeStep s)
    {
        if (_cardByKey.ContainsKey(s.Key))
        {
            return new Outcome(true);
        }

        if (Balance(Wallet(s.Wallet)) < s.Amount)
        {
            return new Outcome(false);
        }

        Journal(s.Wallet.TenantId, (Wallet(s.Wallet), -s.Amount), (Hold(s.Wallet), s.Amount));
        _cardByKey[s.Key] = Cards.Count;
        Cards.Add(new ModelCard(CardId(s.Wallet, s.Key), s.Wallet, s.Amount, s.Merchant, CardPaymentStatus.Authorized, 0));
        return new Outcome(true);
    }

    /// <summary>
    /// A capture below the authorization gives the rest back. One above it, allowed only with the network tolerance, takes the extra from the
    /// wallet as far as the wallet goes and books the remainder as owed to the bank.
    /// </summary>
    private Outcome CaptureCard(CaptureCardStep s)
    {
        var card = Cards[s.Card];
        var most = card.Authorized + card.Authorized * s.OverCaptureBasisPoints / 10_000;
        if (card.Status != CardPaymentStatus.Authorized || s.Amount <= 0 || s.Amount > most)
        {
            return new Outcome(false);
        }

        var lines = new List<(string, long)> { (Hold(card.Wallet), -card.Authorized), (Merchant(card.Wallet, card.Merchant), s.Amount) };
        if (card.Authorized > s.Amount)
        {
            lines.Add((Wallet(card.Wallet), card.Authorized - s.Amount));
        }
        else if (s.Amount > card.Authorized)
        {
            var extra = s.Amount - card.Authorized;
            var available = s.OverCaptureBasisPoints > 0 ? Math.Max(Balance(Wallet(card.Wallet)), 0) : 0;
            var fromWallet = Math.Min(extra, available);
            if (fromWallet > 0)
            {
                lines.Add((Wallet(card.Wallet), -fromWallet));
            }

            if (extra > fromWallet)
            {
                lines.Add((Receivable(card.Wallet), -(extra - fromWallet)));
            }
        }

        Journal(card.Wallet.TenantId, [.. lines]);
        Cards[s.Card] = card with { Status = CardPaymentStatus.Captured, Captured = s.Amount };
        return new Outcome(true);
    }

    private Outcome SettleCard(SettleCardStep s)
    {
        var card = Cards[s.Card];
        if (card.Status != CardPaymentStatus.Captured)
        {
            return new Outcome(false);
        }

        Journal(card.Wallet.TenantId, (Merchant(card.Wallet, card.Merchant), -card.Captured), (Clearing(card.Wallet), card.Captured));
        Cards[s.Card] = card with { Status = CardPaymentStatus.Settled };
        return new Outcome(true);
    }

    private Outcome ReverseCard(ReverseCardStep s)
    {
        var card = Cards[s.Card];
        if (card.Status != CardPaymentStatus.Authorized)
        {
            return new Outcome(false);
        }

        Journal(card.Wallet.TenantId, (Hold(card.Wallet), -card.Authorized), (Wallet(card.Wallet), card.Authorized));
        Cards[s.Card] = card with { Status = CardPaymentStatus.Reversed };
        return new Outcome(true);
    }

    private Outcome RefundCard(RefundCardStep s)
    {
        var card = Cards[s.Card];
        if (card.Status != CardPaymentStatus.Captured)
        {
            return new Outcome(false);
        }

        Journal(card.Wallet.TenantId, (Merchant(card.Wallet, card.Merchant), -card.Captured), (Wallet(card.Wallet), card.Captured));
        Cards[s.Card] = card with { Status = CardPaymentStatus.Refunded };
        return new Outcome(true);
    }

    private Outcome PlaceHold(PlaceHoldStep s)
    {
        if (_holdByKey.ContainsKey(s.Key))
        {
            return new Outcome(true);
        }

        if (Balance(Wallet(s.Wallet)) < s.Amount)
        {
            return new Outcome(false);
        }

        Journal(s.Wallet.TenantId, (Wallet(s.Wallet), -s.Amount), (Hold(s.Wallet), s.Amount));
        _holdByKey[s.Key] = Holds.Count;
        Holds.Add(new ModelHold(HoldId(s.Wallet, s.Key), s.Wallet, s.Amount, s.Merchant, Now.AddSeconds(s.ExpiresInSeconds), FundHoldStatus.Active, 0));
        return new Outcome(true);
    }

    /// <summary>
    /// A hold past its deadline can no longer be captured, even before the worker expires it. A hold that is no longer active refuses the
    /// capture: the key that captured it never gets here, since <see cref="Send"/> answers it from the key's own effect.
    /// </summary>
    private Outcome CaptureHold(CaptureHoldStep s)
    {
        var hold = Holds[s.Hold];
        if (hold.Status == FundHoldStatus.Expired || (hold.Status == FundHoldStatus.Active && Now >= hold.ExpiresAt))
        {
            return new Outcome(false);
        }

        if (hold.Status != FundHoldStatus.Active)
        {
            return new Outcome(false);
        }

        if (s.Amount <= 0 || s.Amount > hold.Amount)
        {
            return new Outcome(false);
        }

        var lines = new List<(string, long)> { (Hold(hold.Wallet), -hold.Amount), (Merchant(hold.Wallet, hold.Merchant), s.Amount) };
        if (hold.Amount > s.Amount)
        {
            lines.Add((Wallet(hold.Wallet), hold.Amount - s.Amount));
        }

        Journal(hold.Wallet.TenantId, [.. lines]);
        Holds[s.Hold] = hold with { Status = FundHoldStatus.Captured, Captured = s.Amount };
        return new Outcome(true);
    }

    private Outcome ReleaseHold(ReleaseHoldStep s)
    {
        var hold = Holds[s.Hold];
        if (hold.Status != FundHoldStatus.Active)
        {
            return new Outcome(false);
        }

        Journal(hold.Wallet.TenantId, (Hold(hold.Wallet), -hold.Amount), (Wallet(hold.Wallet), hold.Amount));
        Holds[s.Hold] = hold with { Status = FundHoldStatus.Released };
        return new Outcome(true);
    }

    private Outcome Expire()
    {
        var expired = 0;
        for (var i = 0; i < Holds.Count; i++)
        {
            var hold = Holds[i];
            if (hold.Status != FundHoldStatus.Active || Now < hold.ExpiresAt)
            {
                continue;
            }

            Journal(hold.Wallet.TenantId, (Hold(hold.Wallet), -hold.Amount), (Wallet(hold.Wallet), hold.Amount));
            Holds[i] = hold with { Status = FundHoldStatus.Expired };
            expired++;
        }

        return new Outcome(true, expired);
    }

    /// <summary>The bank is sent the payout as soon as it is held and answers pending, so a payout that was accepted is already submitted.</summary>
    private Outcome Payout(PayoutStep s)
    {
        if (_payoutByKey.ContainsKey(s.Key))
        {
            return new Outcome(true);
        }

        if (Balance(Wallet(s.Wallet)) < s.Amount)
        {
            return new Outcome(false);
        }

        Journal(s.Wallet.TenantId, (Wallet(s.Wallet), -s.Amount), (Hold(s.Wallet), s.Amount));
        _payoutByKey[s.Key] = Payouts.Count;
        Payouts.Add(new ModelPayout(PayoutId(s.Wallet, s.Key), s.Wallet, s.Amount, PayoutStatus.Submitted));
        return new Outcome(true);
    }

    /// <summary>The bank may repeat an outcome, which changes nothing, but a contradiction or a different amount moves no money and is refused.</summary>
    private Outcome BankEvent(BankEventStep s)
    {
        var payout = Payouts[s.Payout];
        if (s.Amount != payout.Amount)
        {
            return new Outcome(false);
        }

        switch (s.Outcome)
        {
            case BankOutcome.Settled when payout.Status == PayoutStatus.Failed:
            case BankOutcome.Failed when payout.Status == PayoutStatus.Settled:
                return new Outcome(false);
            case BankOutcome.Settled when payout.Status != PayoutStatus.Settled:
                Journal(payout.Wallet.TenantId, (Hold(payout.Wallet), -payout.Amount), (Clearing(payout.Wallet), payout.Amount));
                Payouts[s.Payout] = payout with { Status = PayoutStatus.Settled };
                break;
            case BankOutcome.Failed when payout.Status != PayoutStatus.Failed:
                Journal(payout.Wallet.TenantId, (Hold(payout.Wallet), -payout.Amount), (Wallet(payout.Wallet), payout.Amount));
                Payouts[s.Payout] = payout with { Status = PayoutStatus.Failed };
                break;
        }

        return new Outcome(true);
    }

    private void Journal(string tenant, params (string Account, long Amount)[] lines)
    {
        foreach (var (account, amount) in lines)
        {
            _balances[account] = Balance(account) + amount;
        }

        _journals[tenant] = Journals(tenant) + 1;
    }

    private long Balance(string account) => _balances.GetValueOrDefault(account);

    private static string Wallet(WalletRef w) => AccountCode.Wallet(w.TenantId, w.CustomerId, w.CurrencyCode);

    private static string Hold(WalletRef w) => AccountCode.Hold(w.TenantId, w.CustomerId, w.CurrencyCode);

    private static string Merchant(WalletRef w, string merchant) => AccountCode.Merchant(w.TenantId, merchant, w.CurrencyCode);

    private static string Clearing(WalletRef w) => AccountCode.Clearing(w.TenantId, w.CurrencyCode);

    private static string Receivable(WalletRef w) => AccountCode.CardReceivable(w.TenantId, w.CurrencyCode);
}
