using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Tenancy;

namespace Lab.Accounts.Tests;

/// <summary>
/// The fixture is small enough to add up by hand. Tenant br has a BRL account and a USD account; tenant us has a BRL account. Every
/// expected number below is written out from the events, not computed by the code under test.
/// </summary>
public sealed class TenantAnalyticsTests
{
    private static readonly Guid Brl = Guid.Parse("00000000-0000-4000-8000-000000000001");
    private static readonly Guid Usd = Guid.Parse("00000000-0000-4000-8000-000000000002");
    private static readonly Guid Other = Guid.Parse("00000000-0000-4000-8000-000000000003");
    private static readonly Guid Hot = Guid.Parse("00000000-0000-4000-8000-000000000004");

    private static readonly TenantCatalog Catalog = TenantCatalog.Demo();

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static DateTimeOffset On(string day) => DateTimeOffset.Parse(day + "T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static SubscribedEvent Event(long position, Guid account, IDomainEvent data, string category = Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory) =>
        new(position, StreamId.For(category, account), position, data, new EventMetadata());

    private static IReadOnlyList<SubscribedEvent> Fixture() =>
    [
        Event(1, Brl, new AccountOpened(Guid.NewGuid(), On("2024-12-01"), Brl, Guid.NewGuid(), "BRL", "BR")),
        Event(2, Brl, new MoneyDeposited(Guid.NewGuid(), On("2025-01-08"), 10_000, "BRL", null)),
        Event(3, Brl, new MoneyWithdrawn(Guid.NewGuid(), On("2025-01-15"), 4000, "BRL", null)),
        Event(4, Brl, new MoneyDeposited(Guid.NewGuid(), On("2026-01-06"), 15_050, "BRL", "salário")),
        Event(5, Brl, new MoneyDeposited(Guid.NewGuid(), On("2026-01-07"), 4950, "BRL", null)),
        Event(6, Brl, new CardPurchaseAuthorized(Guid.NewGuid(), On("2026-01-07"), 1234, "BRL", "Padaria", null)),
        Event(7, Brl, new MoneyWithdrawn(Guid.NewGuid(), On("2026-01-13"), 2000, "BRL", null)),
        Event(8, Brl, new MoneyTransferred(Guid.NewGuid(), On("2026-01-14"), 3000, "BRL", Other, "t1:debit")),
        Event(9, Brl, new MoneyDeposited(Guid.NewGuid(), On("2026-01-15"), 500, "BRL", "t2:credit", DepositChannels.Api, Other)),
        Event(10, Brl, new MoneyDeposited(Guid.NewGuid(), On("2026-01-15"), 3000, "BRL", "t1:refund")),
        Event(11, Usd, new AccountOpened(Guid.NewGuid(), On("2024-12-01"), Usd, Guid.NewGuid(), "USD", "br")),
        Event(12, Usd, new MoneyDeposited(Guid.NewGuid(), On("2026-01-06"), 99_900, "USD", null)),
        Event(13, Other, new AccountOpened(Guid.NewGuid(), On("2024-12-01"), Other, Guid.NewGuid(), "BRL", "us")),
        Event(14, Other, new MoneyDeposited(Guid.NewGuid(), On("2026-01-06"), 77_700, "BRL", null)),
    ];

    private static async Task<InMemoryTenantAnalyticsStore> ProjectedAsync(IEnumerable<SubscribedEvent>? more = null)
    {
        var store = new InMemoryTenantAnalyticsStore();
        var projection = new AccountAnalyticsProjection(store, Catalog);
        foreach (var e in Fixture().Concat(more ?? []))
        {
            await projection.ApplyAsync(e, default);
        }

        return store;
    }

    private static TenantAnalytics Service(ITenantAnalyticsStore store, string today = "2026-01-20") => new(store, new FixedTime(On(today)), Catalog);

    private static AnalyticsPoint Point(AnalyticsSeries series, string week, string type) =>
        series.Weeks.Single(w => w.Week.ToString() == week).Movements.Single(m => m.Type == type);

    [Fact]
    public async Task The_weekly_series_matches_the_hand_computed_fixture()
    {
        var store = await ProjectedAsync();

        var series = (await Service(store).SeriesAsync("br", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 25), default)).Value;

        series.TenantId.ShouldBe("br");
        series.Currency.ShouldBe("BRL");
        series.Exponent.ShouldBe(2);
        series.Weeks.Select(w => w.Week.ToString()).ShouldBe(["2026-W02", "2026-W03", "2026-W04"]);
        series.Weeks.Select(w => w.PriorWeek.ToString()).ShouldBe(["2025-W02", "2025-W03", "2025-W04"]);
        series.Weeks[0].Week.Start.ShouldBe(new DateOnly(2026, 1, 5));

        Point(series, "2026-W02", MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 2, 20_000, 1, 10_000));
        Point(series, "2026-W02", MovementTypes.Card).ShouldBe(new AnalyticsPoint(MovementTypes.Card, 1, 1_234, 0, 0));
        Point(series, "2026-W03", MovementTypes.Withdrawal).ShouldBe(new AnalyticsPoint(MovementTypes.Withdrawal, 1, 2_000, 1, 4_000));
        Point(series, "2026-W03", MovementTypes.TransferOut).ShouldBe(new AnalyticsPoint(MovementTypes.TransferOut, 1, 3_000, 0, 0));
        Point(series, "2026-W03", MovementTypes.TransferIn).ShouldBe(new AnalyticsPoint(MovementTypes.TransferIn, 1, 500, 0, 0));
        Point(series, "2026-W03", MovementTypes.TransferReversal).ShouldBe(new AnalyticsPoint(MovementTypes.TransferReversal, 1, 3_000, 0, 0));
        series.Weeks.Single(w => w.Week.ToString() == "2026-W04").Movements.ShouldAllBe(m => m.Count == 0 && m.TotalMinor == 0 && m.PriorCount == 0 && m.PriorTotalMinor == 0);

        series.Totals.Single(t => t.Type == MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 2, 20_000, 1, 10_000));
        series.Totals.Single(t => t.Type == MovementTypes.Withdrawal).ShouldBe(new AnalyticsPoint(MovementTypes.Withdrawal, 1, 2_000, 1, 4_000));
        series.Totals.Sum(t => t.Count).ShouldBe(7);
        series.LastMovementAt.ShouldBe(On("2026-01-15"));
    }

    [Fact]
    public async Task Year_over_year_deltas_follow_the_prior_week_and_say_nothing_about_a_zero_base()
    {
        var series = (await Service(await ProjectedAsync()).SeriesAsync("br", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 25), default)).Value;

        var deposit = Point(series, "2026-W02", MovementTypes.Deposit);
        deposit.CountDelta.ShouldBe(1);
        deposit.TotalDeltaMinor.ShouldBe(10_000);
        deposit.TotalChangeBasisPoints.ShouldBe(10_000);

        var withdrawal = Point(series, "2026-W03", MovementTypes.Withdrawal);
        withdrawal.TotalDeltaMinor.ShouldBe(-2_000);
        withdrawal.TotalChangeBasisPoints.ShouldBe(-5_000);

        var card = Point(series, "2026-W02", MovementTypes.Card);
        card.TotalDeltaMinor.ShouldBe(1_234);
        card.TotalChangeBasisPoints.ShouldBeNull();

        var empty = Point(series, "2026-W04", MovementTypes.Deposit);
        empty.CountDelta.ShouldBe(0);
        empty.TotalDeltaMinor.ShouldBe(0);
        empty.TotalChangeBasisPoints.ShouldBeNull();
    }

    [Theory]
    [InlineData(4L, 3L, 3_333L)]
    [InlineData(2L, 3L, -3_333L)]
    [InlineData(0L, 7L, -10_000L)]
    [InlineData(long.MaxValue, 1L, null)]
    [InlineData(900_719_925_475L, 1L, 9_007_199_254_740_000L)]
    [InlineData(900_719_925_476L, 1L, null)]
    public void Basis_points_truncate_toward_zero_and_are_null_rather_than_wrapped(long now, long prior, long? expected) =>
        new AnalyticsPoint(MovementTypes.Deposit, 1, now, 1, prior).TotalChangeBasisPoints.ShouldBe(expected);

    [Fact]
    public async Task Week_53_has_no_comparable_week_after_a_52_week_year()
    {
        var store = await ProjectedAsync([Event(20, Brl, new MoneyDeposited(Guid.NewGuid(), On("2026-12-30"), 1000, "BRL", null))]);

        var series = (await Service(store, "2027-01-02").SeriesAsync("br", "BRL", new DateOnly(2026, 12, 21), null, default)).Value;

        series.Weeks.Select(w => w.Week.ToString()).ShouldBe(["2026-W52", "2026-W53"]);
        series.Weeks[0].PriorWeek.ToString().ShouldBe("2025-W52");
        series.Weeks[1].PriorWeek.ShouldBeNull();
        var w53 = Point(series, "2026-W53", MovementTypes.Deposit);
        w53.ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 1, 1_000, null, null));
        w53.CountDelta.ShouldBeNull();
        w53.TotalChangeBasisPoints.ShouldBeNull();
        series.Totals.Single(t => t.Type == MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 1, 1_000, 0, 0));
    }

    [Fact]
    public async Task Currencies_are_never_mixed()
    {
        var service = Service(await ProjectedAsync());

        var brl = (await service.SeriesAsync("br", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 11), default)).Value;
        var usd = (await service.SeriesAsync("br", "usd", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 11), default)).Value;

        Point(brl, "2026-W02", MovementTypes.Deposit).TotalMinor.ShouldBe(20_000);
        usd.Currency.ShouldBe("USD");
        Point(usd, "2026-W02", MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 1, 99_900, 0, 0));
        usd.Totals.Sum(t => t.Count).ShouldBe(1);
    }

    [Fact]
    public async Task One_tenant_never_sees_another_even_in_the_same_currency()
    {
        var service = Service(await ProjectedAsync());

        var us = (await service.SeriesAsync("US", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 25), default)).Value;
        var nobody = (await service.SeriesAsync("uk", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 25), default)).Value;

        us.TenantId.ShouldBe("us");
        Point(us, "2026-W02", MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 1, 77_700, 0, 0));
        us.Totals.Sum(t => t.Count).ShouldBe(1);
        nobody.Totals.ShouldAllBe(t => t.Count == 0 && t.TotalMinor == 0);
        nobody.LastMovementAt.ShouldBeNull();
    }

    [Fact]
    public async Task A_redelivered_event_is_counted_once()
    {
        var store = await ProjectedAsync();
        var before = store.Cells();
        var projection = new AccountAnalyticsProjection(store, Catalog);

        await projection.ApplyAsync(Fixture()[3], default);
        await projection.ApplyAsync(Fixture()[^1], default);

        store.Cells().ShouldBe(before);
        (await projection.GetCheckpointAsync(default)).ShouldBe(14);
    }

    [Fact]
    public async Task Resetting_one_source_keeps_the_rows_of_the_other()
    {
        var store = await ProjectedAsync();
        var shards = new ShardAnalyticsProjection(store, Catalog);
        var shard = $"{Hot}:0";
        await shards.ApplyAsync(Event(1, Hot, new AccountShardOpened(Guid.NewGuid(), On("2026-01-01"), Hot, 0, "BRL", "br"), HotShardRouter.StreamCategory) with { Stream = StreamId.For(HotShardRouter.StreamCategory, shard) }, default);
        await shards.ApplyAsync(Event(2, Hot, new AccountShardCredited(Guid.NewGuid(), On("2026-01-06"), 100, 100, "BRL", "tok", null), HotShardRouter.StreamCategory) with { Stream = StreamId.For(HotShardRouter.StreamCategory, shard) }, default);
        var service = Service(store);

        var both = (await service.SeriesAsync("br", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 11), default)).Value;
        Point(both, "2026-W02", MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 3, 20_100, 1, 10_000));

        await new AccountAnalyticsProjection(store, Catalog).ResetAsync(default);
        var onlyShards = (await service.SeriesAsync("br", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 11), default)).Value;
        Point(onlyShards, "2026-W02", MovementTypes.Deposit).ShouldBe(new AnalyticsPoint(MovementTypes.Deposit, 1, 100, 0, 0));
    }

    [Fact]
    public void A_sweep_and_an_opening_are_not_movements()
    {
        AnalyticsClassifier.Classify(new ShardSwept(Guid.NewGuid(), On("2026-01-06"), 0, 3, 1000, 1000, "BRL")).ShouldBeNull();
        AnalyticsClassifier.Classify(new AccountOpened(Guid.NewGuid(), On("2026-01-06"), Brl, Guid.NewGuid(), "BRL")).ShouldBeNull();
        AnalyticsClassifier.Classify(new HotAccountEnabled(Guid.NewGuid(), On("2026-01-06"), 4)).ShouldBeNull();
    }

    [Fact]
    public void Minor_units_follow_the_currency_exponent_and_refuse_to_round()
    {
        AnalyticsClassifier.ToMinor(12.34m, "BRL").ShouldBe(1_234);
        AnalyticsClassifier.ToMinor(1_500m, "JPY").ShouldBe(1_500);
        AnalyticsClassifier.ToMinor(0.001m, "BRL").ShouldBeNull();
        AnalyticsClassifier.ToMinor(1.5m, "JPY").ShouldBeNull();
    }

    [Fact]
    public async Task A_legacy_amount_finer_than_the_currency_never_reaches_the_series_because_reading_it_fails_closed()
    {
        var store = await ProjectedAsync();
        var before = store.Cells();
        var projection = new AccountAnalyticsProjection(store, Catalog);
        var checkpoint = await projection.GetCheckpointAsync(default);
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        var serializer = new EventSerializer(registry, new UpcasterChain(registry, AccountUpcasters.All));
        var legacy = System.Text.Encoding.UTF8.GetBytes(
            """{"eventId":"0198a3b0-0000-7000-8000-000000000015","occurredAt":"2026-01-06T00:00:00+00:00","amount":0.005,"reference":"legacy-fraction","channel":"api"}""");

        Should.Throw<EventUpcastException>(() => serializer.Deserialize("account.money-deposited.v2", legacy, System.Text.Encoding.UTF8.GetBytes("""{"currency":"BRL"}""")))
            .Reason.ShouldContain("money.too_many_decimals");

        store.Cells().ShouldBe(before);
        (await projection.GetCheckpointAsync(default)).ShouldBe(checkpoint);
    }

    [Fact]
    public async Task A_movement_in_another_currency_than_its_stream_is_left_out_and_the_checkpoint_still_moves()
    {
        var store = await ProjectedAsync();
        var before = store.Cells();
        var projection = new AccountAnalyticsProjection(store, Catalog);

        await projection.ApplyAsync(Event(15, Brl, new MoneyDeposited(Guid.NewGuid(), On("2026-01-06"), 500, "USD", "wrong-currency")), default);

        store.Cells().ShouldBe(before);
        (await projection.GetCheckpointAsync(default)).ShouldBe(15);
    }

    [Theory]
    [InlineData("XYZ", null, null, "analytics.invalid_currency")]
    [InlineData(null, null, null, "analytics.invalid_currency")]
    [InlineData("BRL", "2026-02-01", "2026-01-01", "analytics.invalid_range")]
    [InlineData("BRL", "2025-01-01", "2026-01-20", "analytics.range_too_long")]
    public void Inputs_outside_the_limits_are_refused(string? currency, string? from, string? to, string code) =>
        TenantAnalytics.Validate(currency, from is null ? null : DateOnly.Parse(from), to is null ? null : DateOnly.Parse(to), new DateOnly(2026, 1, 20))
            .Error.Code.ShouldBe(code);

    [Fact]
    public void The_default_range_is_the_last_twelve_weeks_up_to_today()
    {
        var (currency, from, to) = TenantAnalytics.Validate(" brl ", null, null, new DateOnly(2026, 1, 20)).Value;

        currency.Code.ShouldBe("BRL");
        to.ToString().ShouldBe("2026-W04");
        from.ToString().ShouldBe("2025-W45");
    }

    [Fact]
    public void A_range_of_exactly_53_weeks_is_accepted() =>
        TenantAnalytics.Validate("BRL", new DateOnly(2025, 1, 20), new DateOnly(2026, 1, 25), new DateOnly(2026, 1, 20)).IsSuccess.ShouldBeTrue();
}
