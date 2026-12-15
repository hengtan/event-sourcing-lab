using System.Globalization;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;

namespace Lab.Accounts.Tests;

/// <summary>
/// Weeks are cut on the tenant's wall clock. Every instant below is written in UTC next to the local time it stands for, taken from the
/// IANA database, so each expectation can be checked by hand against a time zone table.
/// </summary>
public sealed class TenantAnalyticsTimeZoneTests
{
    private static readonly Guid Account = Guid.Parse("00000000-0000-4000-8000-000000000011");

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static DateTimeOffset Utc(string at) => DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);

    private static SubscribedEvent Event(long position, IDomainEvent data) =>
        new(position, StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, Account), position, data, new EventMetadata());

    private static TenantCatalog CatalogWith(string tenant, string zone) =>
        TenantCatalog.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Tenants:{tenant}:Settings:Currency"] = "BRL",
            [$"Tenants:{tenant}:Settings:TimeZone"] = zone,
        }).Build());

    [Theory]
    [InlineData("2026-01-12T01:30:00Z", "America/Sao_Paulo", "2026-W02")]
    [InlineData("2026-01-12T03:00:00Z", "America/Sao_Paulo", "2026-W03")]
    [InlineData("2026-01-11T19:00:00Z", "Pacific/Auckland", "2026-W03")]
    [InlineData("2026-01-11T19:00:00Z", "UTC", "2026-W02")]
    [InlineData("2027-01-04T01:00:00Z", "America/Sao_Paulo", "2026-W53")]
    [InlineData("2027-01-04T01:00:00Z", "UTC", "2027-W01")]
    public void A_movement_lands_in_the_week_of_the_tenant_wall_clock(string utc, string zone, string week) =>
        IsoWeek.Of(Utc(utc), Zone(zone)).ToString().ShouldBe(week);

    [Theory]
    [InlineData("2026-03-09T03:59:00Z", "America/New_York", "2026-W10")]
    [InlineData("2026-03-09T04:00:00Z", "America/New_York", "2026-W11")]
    [InlineData("2026-03-29T22:59:00Z", "Europe/London", "2026-W13")]
    [InlineData("2026-03-29T23:00:00Z", "Europe/London", "2026-W14")]
    [InlineData("2026-10-25T23:59:00Z", "Europe/London", "2026-W43")]
    [InlineData("2026-10-26T00:00:00Z", "Europe/London", "2026-W44")]
    [InlineData("2026-10-25T00:30:00Z", "Europe/London", "2026-W43")]
    [InlineData("2026-10-25T01:30:00Z", "Europe/London", "2026-W43")]
    [InlineData("2018-11-04T02:59:00Z", "America/Sao_Paulo", "2018-W44")]
    [InlineData("2018-11-04T03:00:00Z", "America/Sao_Paulo", "2018-W44")]
    [InlineData("2018-11-05T01:59:00Z", "America/Sao_Paulo", "2018-W44")]
    [InlineData("2018-11-05T02:00:00Z", "America/Sao_Paulo", "2018-W45")]
    public void The_week_boundary_follows_local_midnight_across_daylight_saving_changes(string utc, string zone, string week) =>
        IsoWeek.Of(Utc(utc), Zone(zone)).ToString().ShouldBe(week);

    [Theory]
    [InlineData("America/New_York", 2026, 10, 167)]
    [InlineData("Europe/London", 2026, 13, 167)]
    [InlineData("Europe/London", 2026, 43, 169)]
    [InlineData("America/Sao_Paulo", 2018, 44, 167)]
    [InlineData("America/Sao_Paulo", 2026, 2, 168)]
    public void A_week_that_crosses_a_clock_change_holds_one_hour_less_or_more(string zone, int year, int number, int hours)
    {
        var tz = Zone(zone);
        var week = new IsoWeek(year, number);
        var first = new DateTimeOffset(week.Start.AddDays(-2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        Enumerable.Range(0, 24 * 11).Select(h => first.AddHours(h)).Count(at => IsoWeek.Of(at, tz) == week).ShouldBe(hours);
    }

    [Fact]
    public async Task A_sunday_night_deposit_in_sao_paulo_counts_in_that_week_and_not_the_next()
    {
        var catalog = TenantCatalog.Demo();
        var store = new InMemoryTenantAnalyticsStore();
        var projection = new AccountAnalyticsProjection(store, catalog);
        await projection.ApplyAsync(Event(1, new AccountOpened(Guid.NewGuid(), Utc("2026-01-01T12:00:00Z"), Account, Guid.NewGuid(), "BRL", "br")), default);
        await projection.ApplyAsync(Event(2, new MoneyDeposited(Guid.NewGuid(), Utc("2026-01-12T01:30:00Z"), 8_000, "BRL", null)), default);
        await projection.ApplyAsync(Event(3, new MoneyDeposited(Guid.NewGuid(), Utc("2026-01-12T03:00:00Z"), 2_000, "BRL", null)), default);

        var cells = store.Cells();
        cells.Select(c => (c.TimeZone, Week: c.Week.ToString(), c.TotalMinor)).ShouldBe(
        [
            ("America/Sao_Paulo", "2026-W02", 8_000L),
            ("America/Sao_Paulo", "2026-W03", 2_000L),
        ]);

        var series = (await new TenantAnalytics(store, new FixedTime(Utc("2026-01-20T12:00:00Z")), catalog)
            .SeriesAsync("br", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 18), default)).Value;
        series.TimeZone.ShouldBe("America/Sao_Paulo");
        series.Weeks.Select(w => w.Movements.Single(m => m.Type == MovementTypes.Deposit).TotalMinor).ShouldBe([8_000L, 2_000L]);
    }

    [Theory]
    [InlineData("br", "2026-W02")]
    [InlineData("uk", "2026-W03")]
    public async Task Today_is_the_date_on_the_tenant_wall_clock(string tenant, string lastWeek)
    {
        var service = new TenantAnalytics(new InMemoryTenantAnalyticsStore(), new FixedTime(Utc("2026-01-12T01:30:00Z")), TenantCatalog.Demo());

        var series = (await service.SeriesAsync(tenant, tenant == "uk" ? "GBP" : "BRL", null, null, default)).Value;

        series.To.ToString().ShouldBe(lastWeek);
        series.Weeks.Count.ShouldBe(TenantAnalytics.DefaultWeeks);
    }

    [Fact]
    public async Task Rows_cut_in_an_older_zone_never_mix_with_the_current_one_and_a_rebuild_recuts_them()
    {
        var store = new InMemoryTenantAnalyticsStore();
        var events = new[]
        {
            Event(1, new AccountOpened(Guid.NewGuid(), Utc("2026-01-01T12:00:00Z"), Account, Guid.NewGuid(), "BRL", "acme")),
            Event(2, new MoneyDeposited(Guid.NewGuid(), Utc("2026-01-12T01:30:00Z"), 8_000, "BRL", null)),
        };
        var before = CatalogWith("acme", "UTC");
        var oldProjection = new AccountAnalyticsProjection(store, before);
        foreach (var e in events)
        {
            await oldProjection.ApplyAsync(e, default);
        }

        var after = CatalogWith("acme", "America/Sao_Paulo");
        var clock = new FixedTime(Utc("2026-01-20T12:00:00Z"));
        var stale = (await new TenantAnalytics(store, clock, after).SeriesAsync("acme", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 18), default)).Value;
        stale.Totals.ShouldAllBe(t => t.Count == 0);
        stale.LastMovementAt.ShouldBeNull();

        var newProjection = new AccountAnalyticsProjection(store, after);
        await newProjection.ResetAsync(default);
        foreach (var e in events)
        {
            await newProjection.ApplyAsync(e, default);
        }

        var rebuilt = (await new TenantAnalytics(store, clock, after).SeriesAsync("acme", "BRL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 18), default)).Value;
        rebuilt.Weeks.Select(w => w.Movements.Single(m => m.Type == MovementTypes.Deposit).Count).ShouldBe([1L, 0L]);
        store.Cells().ShouldAllBe(c => c.TimeZone == "America/Sao_Paulo");
    }
}
