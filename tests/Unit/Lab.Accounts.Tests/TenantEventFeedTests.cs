using System.Text;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Domain;
using Lab.EventSourcing;

namespace Lab.Accounts.Tests;

public class TenantEventFeedTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static SubscribedEvent Sub(long position, Guid account, long revision, IDomainEvent e) =>
        new(position, StreamId.For("account", account), revision, e, EventMetadata.Empty);

    private static List<SubscribedEvent> History(int depositsPerAccount, params (Guid Account, string Tenant)[] accounts)
    {
        var events = new List<SubscribedEvent>();
        var position = 0L;
        foreach (var (account, tenant) in accounts)
        {
            events.Add(Sub(position++, account, 0, new AccountOpened(Guid.NewGuid(), T0, account, Guid.NewGuid(), "BRL", tenant)));
        }

        for (var i = 1; i <= depositsPerAccount; i++)
        {
            foreach (var (account, _) in accounts)
            {
                events.Add(Sub(position++, account, i, new MoneyDeposited(Guid.NewGuid(), T0.AddMinutes(i), i * 100L, "BRL", $"ref-{i}")));
            }
        }

        return events;
    }

    private static async Task<(TenantEventFeed Feed, InMemoryTenantEventFeedStore Store)> ProjectAsync(IEnumerable<SubscribedEvent> events)
    {
        var store = new InMemoryTenantEventFeedStore();
        var projection = new TenantEventFeedProjection(store);
        foreach (var e in events)
        {
            await projection.ApplyAsync(e, default);
        }

        return (new TenantEventFeed(store), store);
    }

    private static async Task<List<AccountIntegrationEvent>> DrainAsync(TenantEventFeed feed, string tenant, int limit)
    {
        var seen = new List<AccountIntegrationEvent>();
        string? cursor = null;
        for (var pages = 0; pages < 10_000; pages++)
        {
            var page = (await feed.ReadAsync(tenant, cursor, limit, default)).Value;
            page.Items.Count.ShouldBeLessThanOrEqualTo(limit);
            seen.AddRange(page.Items.Select(i => JsonSerializer.Deserialize<AccountIntegrationEvent>(i.Payload, JsonSerializerOptions.Web)!));
            cursor = page.Next;
            if (!page.HasMore)
            {
                return seen;
            }
        }

        throw new InvalidOperationException("The feed never ended.");
    }

    [Fact]
    public async Task Paging_a_tenant_feed_returns_every_event_of_that_tenant_once_in_order_and_nothing_of_another()
    {
        var uk1 = Guid.NewGuid();
        var uk2 = Guid.NewGuid();
        var us = Guid.NewGuid();
        var history = History(80, (uk1, "uk"), (us, "us"), (uk2, "UK"));
        var (feed, _) = await ProjectAsync(history);

        var ukEvents = await DrainAsync(feed, "uk", 7);
        var usEvents = await DrainAsync(feed, "us", 500);

        var expectedUk = history.Where(e => AccountKeys.IdOf(e.Stream) != us.ToString()).Select(e => e.Data.EventId).ToList();
        ukEvents.Select(e => e.EventId).ShouldBe(expectedUk);
        ukEvents.Select(e => e.EventId).Distinct().Count().ShouldBe(ukEvents.Count);
        ukEvents.ShouldAllBe(e => e.AccountId == uk1 || e.AccountId == uk2);
        usEvents.Count.ShouldBe(81);
        usEvents.ShouldAllBe(e => e.AccountId == us);
    }

    [Fact]
    public async Task Each_item_carries_the_same_envelope_the_broker_receives_and_nothing_more()
    {
        var account = Guid.NewGuid();
        var history = History(3, (account, "uk"));
        var (feed, _) = await ProjectAsync(history);

        var page = (await feed.ReadAsync("uk", null, 10, default)).Value;

        page.Items.Select(i => i.Payload).ShouldBe(history.Select(e => AccountIntegrationMapper.Map(e)!.Payload));
        var root = JsonDocument.Parse(page.Items[0].Payload).RootElement;
        root.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["accountId", "data", "eventId", "occurredAt", "type", "version"]);
    }

    [Fact]
    public async Task Resuming_from_an_older_cursor_delivers_the_same_events_again_with_the_same_ids()
    {
        var account = Guid.NewGuid();
        var (feed, _) = await ProjectAsync(History(10, (account, "uk")));

        var first = (await feed.ReadAsync("uk", null, 4, default)).Value;
        var second = (await feed.ReadAsync("uk", first.Next, 4, default)).Value;
        var replay = (await feed.ReadAsync("uk", first.Next, 4, default)).Value;

        replay.Items.ShouldBe(second.Items);
        second.Items.ShouldNotContain(i => first.Items.Contains(i));
    }

    [Fact]
    public async Task Replaying_the_history_into_the_same_store_writes_no_duplicate()
    {
        var account = Guid.NewGuid();
        var history = History(5, (account, "uk"));
        var (feed, store) = await ProjectAsync(history);
        var projection = new TenantEventFeedProjection(store);

        foreach (var e in history)
        {
            await projection.ApplyAsync(e, default);
        }

        var page = (await feed.ReadAsync("uk", null, 100, default)).Value;
        page.Items.Count.ShouldBe(6);
        page.HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task An_empty_page_keeps_the_cursor_so_the_caller_can_poll_from_where_it_stopped()
    {
        var account = Guid.NewGuid();
        var (feed, _) = await ProjectAsync(History(1, (account, "uk")));

        var all = (await feed.ReadAsync("uk", null, 10, default)).Value;
        var after = (await feed.ReadAsync("uk", all.Next, 10, default)).Value;
        var none = (await feed.ReadAsync("br", null, 10, default)).Value;

        after.Items.ShouldBeEmpty();
        after.Next.ShouldBe(all.Next);
        after.HasMore.ShouldBeFalse();
        none.Items.ShouldBeEmpty();
        none.Next.ShouldBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(TenantEventFeed.MaxLimit + 1)]
    public async Task A_limit_outside_one_to_the_maximum_is_refused(int limit)
    {
        var result = await new TenantEventFeed(new InMemoryTenantEventFeedStore()).ReadAsync("uk", null, limit, default);

        result.Error.Code.ShouldBe("events.invalid_limit");
    }

    [Fact]
    public void A_cursor_round_trips_for_its_own_tenant_whatever_the_case_of_the_tenant_id()
    {
        var cursor = FeedCursor.Encode("uk", 1234);

        FeedCursor.Decode(cursor, "uk").Value.ShouldBe(1234);
        FeedCursor.Decode(cursor, "UK").Value.ShouldBe(1234);
        Encoding.UTF8.GetString(Convert.FromBase64String(cursor.PadRight(cursor.Length + ((4 - (cursor.Length % 4)) % 4), '=')))
            .ShouldNotContain("uk");
    }

    [Fact]
    public void A_cursor_minted_for_another_tenant_is_refused()
    {
        FeedCursor.Decode(FeedCursor.Encode("us", 10), "uk").Error.Code.ShouldBe("events.invalid_cursor");
    }

    public static TheoryData<string> Malformed => new()
    {
        string.Empty,
        "not a cursor",
        "%%%",
        new string('a', 200),
        B64("f1.0123456789abcdef"),
        B64("f2.0123456789abcdef.5"),
        B64("f1.0123456789abcdef.-5"),
        B64("f1.0123456789abcdef.5.6"),
        B64("f1.0123456789abcdef.99999999999999999999999"),
        "Zg",
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task A_malformed_cursor_is_refused_with_the_same_code(string cursor)
    {
        var result = await new TenantEventFeed(new InMemoryTenantEventFeedStore()).ReadAsync("uk", cursor, 10, default);

        result.Error.Code.ShouldBe("events.invalid_cursor");
    }

    private static string B64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
