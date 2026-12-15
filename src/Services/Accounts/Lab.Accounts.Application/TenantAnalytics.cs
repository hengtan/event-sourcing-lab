using System.Globalization;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;
using Lab.SharedKernel;
using Lab.Tenancy;

namespace Lab.Accounts.Application;

public static class MovementTypes
{
    public const string Deposit = "deposit";
    public const string Withdrawal = "withdrawal";
    public const string Card = "card";
    public const string TransferIn = "transfer-in";
    public const string TransferOut = "transfer-out";
    public const string TransferReversal = "transfer-reversal";

    public static IReadOnlyList<string> All { get; } = [Deposit, Withdrawal, Card, TransferIn, TransferOut, TransferReversal];
}

/// <summary>An ISO 8601 week: it starts on Monday, and week 1 is the one holding the year's first Thursday, so a year has 52 or 53 weeks.</summary>
public readonly record struct IsoWeek(int Year, int Week) : IComparable<IsoWeek>
{
    public static IsoWeek Of(DateOnly day)
    {
        var at = day.ToDateTime(TimeOnly.MinValue);
        return new IsoWeek(ISOWeek.GetYear(at), ISOWeek.GetWeekOfYear(at));
    }

    /// <summary>
    /// The week an instant falls in on the wall clock of a zone. Converting an instant to local time is never ambiguous, even in the hour
    /// daylight saving repeats or skips, so a movement lands in exactly one week, and the week itself may last 167 or 169 hours.
    /// </summary>
    public static IsoWeek Of(DateTimeOffset at, TimeZoneInfo zone) => Of(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime));

    public DateOnly Start => DateOnly.FromDateTime(ISOWeek.ToDateTime(Year, Week, DayOfWeek.Monday));

    public IsoWeek Next() => Of(Start.AddDays(7));

    /// <summary>The same week number one ISO year earlier, or null for week 53 when the year before has only 52 weeks, because no week is comparable.</summary>
    public IsoWeek? YearEarlier() => Week <= ISOWeek.GetWeeksInYear(Year - 1) ? new IsoWeek(Year - 1, Week) : null;

    public int CompareTo(IsoWeek other) => Year != other.Year ? Year.CompareTo(other.Year) : Week.CompareTo(other.Week);

    public override string ToString() => $"{Year:D4}-W{Week:D2}";

    public static bool operator <(IsoWeek left, IsoWeek right) => left.CompareTo(right) < 0;

    public static bool operator >(IsoWeek left, IsoWeek right) => left.CompareTo(right) > 0;

    public static bool operator <=(IsoWeek left, IsoWeek right) => left.CompareTo(right) <= 0;

    public static bool operator >=(IsoWeek left, IsoWeek right) => left.CompareTo(right) >= 0;
}

/// <summary>Which tenant and currency a stream's movements belong to, fixed when the account or the hot account shard opens.</summary>
public sealed record AnalyticsSource(string StreamKey, string TenantId, string Currency);

/// <summary>TimeZone is the IANA id the week was cut in, so rows bucketed under an older zone never mix with the current one.</summary>
public sealed record AnalyticsMovement(string TenantId, string Currency, string TimeZone, IsoWeek Week, string Type, long AmountMinor, DateTimeOffset At);

/// <summary>One stored row: how many movements of one type a tenant had in one week of its time zone and one currency, and their sum in minor units.</summary>
public sealed record AnalyticsCell(string TenantId, string Currency, string TimeZone, IsoWeek Week, string Type, long Count, long TotalMinor, DateTimeOffset LastAt);

public static class AnalyticsClassifier
{
    /// <summary>
    /// The movement an event stands for, in the minor units the event carries. A transfer saga credits the destination with a reference
    /// ending in ":credit" and refunds the origin with ":refund", so a deposit with either is not new money from outside. A sweep only moves
    /// money a hot account shard already counted, and an opening moves nothing.
    /// </summary>
    public static (string Type, Money Amount)? Classify(IDomainEvent @event) => @event switch
    {
        MoneyDeposited d => (Incoming(d.Reference, d.CounterpartyAccountId), d.Amount),
        AccountShardCredited c => (Incoming(c.Reference, c.CounterpartyAccountId), c.Amount),
        MoneyWithdrawn w => (MovementTypes.Withdrawal, w.Amount),
        CardPurchaseAuthorized c => (MovementTypes.Card, c.Amount),
        MoneyTransferred t => (MovementTypes.TransferOut, t.Amount),
        _ => null,
    };

    private static string Incoming(string? reference, Guid? counterparty) =>
        reference is not null && reference.EndsWith(":refund", StringComparison.Ordinal) ? MovementTypes.TransferReversal
        : (reference is not null && reference.EndsWith(":credit", StringComparison.Ordinal)) || counterparty is not null ? MovementTypes.TransferIn
        : MovementTypes.Deposit;

    /// <summary>
    /// Exact or nothing: an amount with more decimals than the currency allows, which only events written before amounts were checked
    /// can carry, returns null so the movement is left out of the series instead of being rounded into it.
    /// </summary>
    public static long? ToMinor(decimal amount, string currency)
    {
        var money = Money.FromMajor(amount, currency);
        return money.IsSuccess ? money.Value.Minor : null;
    }
}

public interface ITenantAnalyticsStore
{
    Task<AnalyticsSource?> StreamAsync(string projection, string streamKey, CancellationToken ct);

    /// <summary>
    /// Atomic: the stream, the movement and the checkpoint commit together, or none does. A position at or below the checkpoint was already
    /// counted and changes nothing, which is what makes an increment safe to deliver twice.
    /// </summary>
    Task ApplyAsync(string projection, long position, AnalyticsSource? opened, AnalyticsMovement? movement, CancellationToken ct);

    /// <summary>
    /// Rows of one tenant in one currency, cut in one time zone, whose week starts between the two dates, summed over every projection
    /// that writes them.
    /// </summary>
    Task<IReadOnlyList<AnalyticsCell>> ReadAsync(string tenantId, string currency, string timeZone, DateOnly fromStart, DateOnly toStart, CancellationToken ct);

    Task<DateTimeOffset?> LastMovementAtAsync(string tenantId, string currency, string timeZone, CancellationToken ct);

    Task<long?> GetCheckpointAsync(string projection, CancellationToken ct);

    /// <summary>Removes only what this projection wrote, so rebuilding one source never erases the rows of the other.</summary>
    Task ResetAsync(string projection, CancellationToken ct);
}

public sealed class InMemoryTenantAnalyticsStore : ITenantAnalyticsStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Projection, string Key), AnalyticsSource> _streams = [];
    private readonly Dictionary<(string Projection, string Tenant, string Currency, string Zone, IsoWeek Week, string Type), AnalyticsCell> _cells = [];
    private readonly Dictionary<string, long> _checkpoints = [];

    public IReadOnlyList<AnalyticsCell> Cells()
    {
        lock (_gate)
        {
            return [.. Merge(_cells.Values)
                .OrderBy(c => c.TenantId, StringComparer.Ordinal).ThenBy(c => c.Currency, StringComparer.Ordinal)
                .ThenBy(c => c.TimeZone, StringComparer.Ordinal).ThenBy(c => c.Week).ThenBy(c => c.Type, StringComparer.Ordinal)];
        }
    }

    public Task<AnalyticsSource?> StreamAsync(string projection, string streamKey, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_streams.GetValueOrDefault((projection, streamKey)));
        }
    }

    public Task ApplyAsync(string projection, long position, AnalyticsSource? opened, AnalyticsMovement? movement, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_checkpoints.TryGetValue(projection, out var done) && position <= done)
            {
                return Task.CompletedTask;
            }

            if (opened is not null)
            {
                _streams.TryAdd((projection, opened.StreamKey), opened);
            }

            if (movement is not null)
            {
                var key = (projection, movement.TenantId, movement.Currency, movement.TimeZone, movement.Week, movement.Type);
                _cells[key] = _cells.TryGetValue(key, out var cell)
                    ? cell with
                    {
                        Count = checked(cell.Count + 1),
                        TotalMinor = checked(cell.TotalMinor + movement.AmountMinor),
                        LastAt = movement.At > cell.LastAt ? movement.At : cell.LastAt,
                    }
                    : new AnalyticsCell(movement.TenantId, movement.Currency, movement.TimeZone, movement.Week, movement.Type, 1, movement.AmountMinor, movement.At);
            }

            _checkpoints[projection] = position;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AnalyticsCell>> ReadAsync(string tenantId, string currency, string timeZone, DateOnly fromStart, DateOnly toStart, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AnalyticsCell>>([.. Merge(_cells.Values.Where(c =>
                c.TenantId == tenantId && c.Currency == currency && c.TimeZone == timeZone && c.Week.Start >= fromStart && c.Week.Start <= toStart))]);
        }
    }

    public Task<DateTimeOffset?> LastMovementAtAsync(string tenantId, string currency, string timeZone, CancellationToken ct)
    {
        lock (_gate)
        {
            var mine = _cells.Values.Where(c => c.TenantId == tenantId && c.Currency == currency && c.TimeZone == timeZone).Select(c => (DateTimeOffset?)c.LastAt);
            return Task.FromResult(mine.Max());
        }
    }

    public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<long?>(_checkpoints.TryGetValue(projection, out var p) ? p : null);
        }
    }

    public Task ResetAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var key in _streams.Keys.Where(k => k.Projection == projection).ToList())
            {
                _streams.Remove(key);
            }

            foreach (var key in _cells.Keys.Where(k => k.Projection == projection).ToList())
            {
                _cells.Remove(key);
            }

            _checkpoints.Remove(projection);
        }

        return Task.CompletedTask;
    }

    private static IEnumerable<AnalyticsCell> Merge(IEnumerable<AnalyticsCell> cells) =>
        cells.GroupBy(c => (c.TenantId, c.Currency, c.TimeZone, c.Week, c.Type)).Select(g => g.Aggregate((a, b) => a with
        {
            Count = checked(a.Count + b.Count),
            TotalMinor = checked(a.TotalMinor + b.TotalMinor),
            LastAt = b.LastAt > a.LastAt ? b.LastAt : a.LastAt,
        }));
}

/// <summary>
/// Shared by the two analytics projections: the account streams carry deposits, withdrawals, card purchases and transfers, and the hot
/// account shard streams carry the deposits a hot account takes. Each keeps its own checkpoint and its own rows in the same tables. The
/// week is cut in the tenant's time zone from the catalog, read when the event is applied, so changing a tenant's zone needs a rebuild.
/// </summary>
public abstract class TenantAnalyticsProjection(ITenantAnalyticsStore store, TenantCatalog catalog) : IProjection
{
    public abstract string Name { get; }

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    protected abstract AnalyticsSource? Opened(SubscribedEvent e);

    public async Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
    {
        var key = e.Stream.Value;
        var opened = Opened(e);
        var classified = AnalyticsClassifier.Classify(e.Data);
        if (opened is null && classified is null)
        {
            await store.ApplyAsync(Name, e.Position, null, null, ct);
            return;
        }

        var stream = opened ?? await store.StreamAsync(Name, key, ct)
            ?? throw new InvalidOperationException($"Event {e.Data.GetType().Name} arrived before its stream was opened on {e.Stream}.");
        var movement = classified is { } c && string.Equals(c.Amount.Currency.Code, stream.Currency, StringComparison.Ordinal)
            ? Movement(stream, catalog.TimeZoneOf(stream.TenantId), c.Type, c.Amount.Minor, e.Data.OccurredAt)
            : null;
        await store.ApplyAsync(Name, e.Position, opened, movement, ct);
    }

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);

    private static AnalyticsMovement Movement(AnalyticsSource stream, TimeZoneInfo zone, string type, long amountMinor, DateTimeOffset at) =>
        new(stream.TenantId, stream.Currency, zone.Id, IsoWeek.Of(at, zone), type, amountMinor, at);

    protected static AnalyticsSource Stream(SubscribedEvent e, string tenantId, string currency) =>
        new(e.Stream.Value, TenantEventFeed.Normalize(tenantId), currency.ToUpperInvariant());
}

public sealed class AccountAnalyticsProjection(ITenantAnalyticsStore store, TenantCatalog catalog) : TenantAnalyticsProjection(store, catalog)
{
    public const string ProjectionName = "accounts-tenant-analytics";

    public override string Name => ProjectionName;

    protected override AnalyticsSource? Opened(SubscribedEvent e) => e.Data is AccountOpened o ? Stream(e, o.TenantId, o.Currency) : null;
}

public sealed class ShardAnalyticsProjection(ITenantAnalyticsStore store, TenantCatalog catalog) : TenantAnalyticsProjection(store, catalog)
{
    public const string ProjectionName = "accounts-tenant-analytics-shards";

    public override string Name => ProjectionName;

    protected override AnalyticsSource? Opened(SubscribedEvent e) => e.Data is AccountShardOpened o ? Stream(e, o.TenantId, o.Currency) : null;
}

/// <summary>
/// <see cref="Prior"/> is the same ISO week one year earlier. It is null when that week does not exist (week 53 after a 52 week year),
/// and a zero cell when it exists but had no movement, so "nothing to compare" and "nothing happened" never look the same.
/// </summary>
public sealed record AnalyticsPoint(string Type, long Count, long TotalMinor, long? PriorCount, long? PriorTotalMinor)
{
    public long? CountDelta => PriorCount is { } p ? Count - p : null;

    public long? TotalDeltaMinor => PriorTotalMinor is { } p ? checked(TotalMinor - p) : null;

    /// <summary>
    /// The change against the prior year in basis points, truncated toward zero. Null when there is no prior year or it was zero, since a
    /// percentage of nothing is not a number, and null too when the ratio falls outside <see cref="JsonSafe.MaxInteger"/>, instead of a
    /// value a JavaScript reader would round.
    /// </summary>
    public long? TotalChangeBasisPoints
    {
        get
        {
            if (PriorTotalMinor is not { } p || p == 0)
            {
                return null;
            }

            var change = ((Int128)TotalMinor - p) * 10_000 / p;
            return change >= -JsonSafe.MaxInteger && change <= JsonSafe.MaxInteger ? (long)change : null;
        }
    }
}

/// <summary>
/// The largest integer a JSON reader that parses numbers as IEEE 754 doubles, JavaScript among them, reads back exactly: 2^53 - 1.
/// Minor unit totals have no such bound, so they travel as strings; a number field must stay inside it.
/// </summary>
public static class JsonSafe
{
    public const long MaxInteger = 9_007_199_254_740_991;
}

public sealed record AnalyticsWeek(IsoWeek Week, IsoWeek? PriorWeek, IReadOnlyList<AnalyticsPoint> Movements);

public sealed record AnalyticsSeries(
    string TenantId, string Currency, string TimeZone, int Exponent, IsoWeek From, IsoWeek To, DateTimeOffset? LastMovementAt,
    IReadOnlyList<AnalyticsWeek> Weeks, IReadOnlyList<AnalyticsPoint> Totals);

public sealed class TenantAnalytics(ITenantAnalyticsStore store, TimeProvider time, TenantCatalog catalog)
{
    public const int DefaultWeeks = 12;
    public const int MaxWeeks = 53;

    public static readonly Error InvalidCurrency = Error.Validation("analytics.invalid_currency", "currency must be a supported ISO 4217 code.");

    public static readonly Error InvalidRange = Error.Validation("analytics.invalid_range", "from must be on or before to.");

    public static readonly Error RangeTooLong = Error.Validation("analytics.range_too_long", $"The range can cover at most {MaxWeeks} weeks.");

    /// <summary>
    /// Defaults to the last <see cref="DefaultWeeks"/> weeks up to today, where today is the date on the tenant's wall clock. Both ends are
    /// dates and widen to the ISO week they fall in.
    /// </summary>
    public static Result<(Currency Currency, IsoWeek From, IsoWeek To)> Validate(string? currency, DateOnly? from, DateOnly? to, DateOnly today)
    {
        if (!Currency.TryFrom(currency?.Trim().ToUpperInvariant(), out var iso))
        {
            return InvalidCurrency;
        }

        var last = IsoWeek.Of(to ?? today);
        var first = IsoWeek.Of(from ?? last.Start.AddDays(-7 * (DefaultWeeks - 1)));
        if (first > last)
        {
            return InvalidRange;
        }

        return (last.Start.DayNumber - first.Start.DayNumber) / 7 + 1 > MaxWeeks ? RangeTooLong : (iso, first, last);
    }

    public async Task<Result<AnalyticsSeries>> SeriesAsync(string tenantId, string? currency, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var tenant = TenantEventFeed.Normalize(tenantId);
        var zone = catalog.TimeZoneOf(tenant);
        var valid = Validate(currency, from, to, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime));
        if (valid.IsFailure)
        {
            return valid.Error;
        }

        var (iso, first, last) = valid.Value;
        var earliest = first.YearEarlier() ?? new IsoWeek(first.Year - 1, ISOWeek.GetWeeksInYear(first.Year - 1));
        var cells = await store.ReadAsync(tenant, iso.Code, zone.Id, earliest.Start, last.Start, ct);
        var byKey = cells.ToDictionary(c => (c.Week, c.Type));

        var weeks = new List<AnalyticsWeek>();
        for (var week = first; week <= last; week = week.Next())
        {
            var prior = week.YearEarlier();
            weeks.Add(new AnalyticsWeek(week, prior, [.. MovementTypes.All.Select(type => Point(byKey, type, week, prior))]));
        }

        var totals = MovementTypes.All.Select(type =>
        {
            var points = weeks.Select(w => w.Movements.Single(m => m.Type == type)).ToList();
            var comparable = points.Where(p => p.PriorCount is not null).ToList();
            return new AnalyticsPoint(
                type, points.Sum(p => p.Count), points.Aggregate(0L, (sum, p) => checked(sum + p.TotalMinor)),
                comparable.Count == 0 ? null : comparable.Sum(p => p.PriorCount!.Value),
                comparable.Count == 0 ? null : comparable.Aggregate(0L, (sum, p) => checked(sum + p.PriorTotalMinor!.Value)));
        }).ToList();

        var lastAt = await store.LastMovementAtAsync(tenant, iso.Code, zone.Id, ct);
        return new AnalyticsSeries(tenant, iso.Code, zone.Id, iso.Exponent, first, last, lastAt, weeks, totals);
    }

    private static AnalyticsPoint Point(Dictionary<(IsoWeek, string), AnalyticsCell> cells, string type, IsoWeek week, IsoWeek? prior)
    {
        var now = cells.GetValueOrDefault((week, type));
        var then = prior is { } p ? cells.GetValueOrDefault((p, type)) : null;
        return new AnalyticsPoint(
            type, now?.Count ?? 0, now?.TotalMinor ?? 0,
            prior is null ? null : then?.Count ?? 0, prior is null ? null : then?.TotalMinor ?? 0);
    }
}
