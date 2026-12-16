using System.Globalization;
using CsCheck;
using Lab.Tenancy;

namespace Lab.Ledger.Tests.Model;

/// <summary>
/// Who and what a generated sequence can touch: two tenants that both book in two currencies, two customers per tenant and two merchants.
/// Both tenants share both currencies, so an account is told apart from its twin in the other tenant only by the tenant in its name.
/// </summary>
public static class Universe
{
    public static readonly string[] Tenants = ["uk", "ie"];

    public static readonly string[] Currencies = ["GBP", "EUR"];

    public static readonly string[] Merchants = ["shop", "pump"];

    public const int CustomersPerTenant = 2;

    public const string Destination = "GB00LAB00000000000001";

    public static TenantCatalog Catalog { get; } = new(
        TenantCatalog.PlatformBaseline,
        new Dictionary<string, TenantDefinition>
        {
            ["uk"] = new() { Settings = new TenantOverrides { Name = "Model Bank UK", Currency = "GBP", TimeZone = "Europe/London", Locale = "en-GB" } },
            ["ie"] = new() { Settings = new TenantOverrides { Name = "Model Bank IE", Currency = "EUR", TimeZone = "Europe/Dublin", Locale = "en-IE" } },
        });

    public static Guid Customer(int tenant, int customer) =>
        Guid.Parse(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-{tenant:D6}{customer:D6}"));

    public static string Money(long minor) => (minor / 100m).ToString("0.00", CultureInfo.InvariantCulture);
}

public sealed record WalletRef(int Tenant, int Customer, int Currency)
{
    public string TenantId => Universe.Tenants[Tenant];

    public Guid CustomerId => Universe.Customer(Tenant, Customer);

    public string CurrencyCode => Universe.Currencies[Currency];

    public override string ToString() => $"{TenantId}/customer{Customer}/{CurrencyCode}";
}

public enum BankOutcome
{
    Created,
    Settled,
    Failed,
}

/// <summary>
/// One generated step. Steps that act on a card, a hold or a payout name it by slot, resolved at run time against the ones that exist, so a
/// sequence never depends on ids and the shrinker can drop any step without breaking the ones after it. A step with nothing to act on is skipped.
/// </summary>
public abstract record LedgerOp;

public sealed record FundOp(WalletRef Wallet, long Amount) : LedgerOp
{
    public override string ToString() => $"fund {Wallet} {Universe.Money(Amount)}";
}

public sealed record AuthorizeOp(WalletRef Wallet, long Amount, int Merchant) : LedgerOp
{
    public override string ToString() => $"authorize a card on {Wallet} for {Universe.Money(Amount)} at {Universe.Merchants[Merchant]}";
}

public sealed record CaptureCardOp(int Card, int Percent, bool OverCapture) : LedgerOp
{
    public override string ToString() => $"capture card slot {Card} at {Percent}% of the authorization{(OverCapture ? " with the network tolerance" : string.Empty)}";
}

public sealed record SettleCardOp(int Card) : LedgerOp
{
    public override string ToString() => $"settle card slot {Card}";
}

public sealed record ReverseCardOp(int Card) : LedgerOp
{
    public override string ToString() => $"reverse card slot {Card}";
}

public sealed record RefundCardOp(int Card) : LedgerOp
{
    public override string ToString() => $"refund card slot {Card}";
}

public sealed record PlaceHoldOp(WalletRef Wallet, long Amount, int Merchant, int ExpiresInMinutes) : LedgerOp
{
    public override string ToString() =>
        $"place a hold on {Wallet} for {Universe.Money(Amount)} at {Universe.Merchants[Merchant]}, expiring in {ExpiresInMinutes} min";
}

public sealed record CaptureHoldOp(int Hold, int Percent) : LedgerOp
{
    public override string ToString() => $"capture hold slot {Hold} at {Percent}% of the hold";
}

public sealed record ReleaseHoldOp(int Hold) : LedgerOp
{
    public override string ToString() => $"release hold slot {Hold}";
}

public sealed record PayoutOp(WalletRef Wallet, long Amount) : LedgerOp
{
    public override string ToString() => $"request a payout from {Wallet} of {Universe.Money(Amount)}";
}

public sealed record BankEventOp(int Payout, BankOutcome Outcome, bool WrongAmount) : LedgerOp
{
    public override string ToString() => $"bank says payout slot {Payout} {Outcome.ToString().ToLowerInvariant()}{(WrongAmount ? " with a different amount" : string.Empty)}";
}

public sealed record AdvanceTimeOp(int Minutes) : LedgerOp
{
    public override string ToString() => $"advance the clock {Minutes} min";
}

public sealed record ExpireOp : LedgerOp
{
    public override string ToString() => "run the hold expiry worker";
}

public sealed record RepeatOp(int Sent) : LedgerOp
{
    public override string ToString() => $"repeat sent command slot {Sent} with its Idempotency-Key";
}

public sealed record RestartOp : LedgerOp
{
    public override string ToString() => "restart the process (empty idempotency cache)";
}

/// <summary>Two steps sent at once. Each holds its first write to the book until both have decided, the worst interleaving for a check-then-act.</summary>
public sealed record RaceOp(LedgerOp First, LedgerOp Second) : LedgerOp
{
    public override string ToString() => $"race [{First}] against [{Second}]";
}

public static class LedgerGen
{
    /// <summary>The longest sequence. Every profile and both books use this one generator, so a seed replays the same sequence anywhere.</summary>
    public const int MaxSteps = 80;

    private static readonly Gen<WalletRef> Wallet =
        Gen.Select(Gen.Int[0, Universe.Tenants.Length - 1], Gen.Int[0, Universe.CustomersPerTenant - 1], Gen.Int[0, Universe.Currencies.Length - 1],
            (tenant, customer, currency) => new WalletRef(tenant, customer, currency));

    private static readonly Gen<long> Deposit = Gen.Long[1, 200_00];

    private static readonly Gen<long> Spend = Gen.Long[1, 100_00];

    private static readonly Gen<int> Slot = Gen.Int[0, 7];

    private static readonly Gen<int> Merchant = Gen.Int[0, Universe.Merchants.Length - 1];

    private static readonly Gen<int> Expiry = Gen.OneOfConst(2, 60, 1_440, 10_080);

    private static readonly Gen<LedgerOp> Fund = Gen.Select(Wallet, Deposit, (w, a) => (LedgerOp)new FundOp(w, a));

    private static readonly Gen<LedgerOp> Authorize = Gen.Select(Wallet, Spend, Merchant, (w, a, m) => (LedgerOp)new AuthorizeOp(w, a, m));

    private static readonly Gen<LedgerOp> PlaceHold =
        Gen.Select(Wallet, Spend, Merchant, Expiry, (w, a, m, e) => (LedgerOp)new PlaceHoldOp(w, a, m, e));

    private static readonly Gen<LedgerOp> Spending = Gen.Frequency((1, Authorize), (1, PlaceHold));

    public static readonly Gen<LedgerOp> Op = Gen.Frequency(
        (14, Fund),
        (8, Authorize),
        (5, Gen.Select(Slot, Gen.Int[1, 130], Gen.FrequencyConst((4, false), (1, true)), (c, p, o) => (LedgerOp)new CaptureCardOp(c, p, o))),
        (3, Slot.Select(c => (LedgerOp)new SettleCardOp(c))),
        (3, Slot.Select(c => (LedgerOp)new ReverseCardOp(c))),
        (2, Slot.Select(c => (LedgerOp)new RefundCardOp(c))),
        (6, PlaceHold),
        (4, Gen.Select(Slot, Gen.Int[1, 120], (h, p) => (LedgerOp)new CaptureHoldOp(h, p))),
        (3, Slot.Select(h => (LedgerOp)new ReleaseHoldOp(h))),
        (4, Gen.Select(Wallet, Spend, (w, a) => (LedgerOp)new PayoutOp(w, a))),
        (5, Gen.Select(Slot, Gen.Enum<BankOutcome>(), Gen.FrequencyConst((9, false), (1, true)), (p, o, w) => (LedgerOp)new BankEventOp(p, o, w))),
        (3, Gen.OneOfConst(1, 30, 120, 1_440, 4_320).Select(m => (LedgerOp)new AdvanceTimeOp(m))),
        (3, Gen.Const<LedgerOp>(new ExpireOp())),
        (5, Gen.Int[0, 31].Select(s => (LedgerOp)new RepeatOp(s))),
        (2, Gen.Const<LedgerOp>(new RestartOp())),
        (4, Gen.Select(Slot, Gen.Int[1, 100], (c, p) => (LedgerOp)new RaceOp(new CaptureCardOp(c, p, false), new ReverseCardOp(c)))),
        (3, Gen.Select(Slot, Gen.Int[1, 100], (h, p) => (LedgerOp)new RaceOp(new CaptureHoldOp(h, p), new ReleaseHoldOp(h)))),
        (2, Slot.Select(h => (LedgerOp)new RaceOp(new ReleaseHoldOp(h), new ExpireOp()))),
        (3, Gen.Select(Wallet, Spend, Spend, Spending, Spending, SameWallet)));

    public static readonly Gen<LedgerOp[]> Sequence = Op.Array[1, MaxSteps];

    public static string Print(IReadOnlyList<LedgerOp> ops) =>
        string.Join(Environment.NewLine, ops.Select((op, i) => string.Create(CultureInfo.InvariantCulture, $"{i + 1,3}. {op}")));

    /// <summary>Two spends drawn independently, then pointed at the same wallet with the amounts drawn here, so they compete for one balance.</summary>
    private static LedgerOp SameWallet(WalletRef wallet, long first, long second, LedgerOp a, LedgerOp b) =>
        new RaceOp(OnWallet(a, wallet, first), OnWallet(b, wallet, second));

    private static LedgerOp OnWallet(LedgerOp spend, WalletRef wallet, long amount) => spend switch
    {
        AuthorizeOp authorize => authorize with { Wallet = wallet, Amount = amount },
        PlaceHoldOp hold => hold with { Wallet = wallet, Amount = amount },
        _ => spend,
    };
}
