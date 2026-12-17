using System.Net.Http.Json;
using Lab.Kafka;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Messaging;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Lab.Ledger.IntegrationTests;

public sealed class PostgresOpsStoreTests : IAsyncLifetime
{
    private const string Connection = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private static readonly DateTimeOffset T0 = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private NpgsqlDataSource _data = null!;
    private PostgresOpsStore _store = null!;
    private readonly string _tenant = "t" + Guid.NewGuid().ToString("N")[..8];

    public async Task InitializeAsync()
    {
        if (!RequiresInfraFactAttribute.IsReachable(5432))
        {
            return;
        }

        _data = NpgsqlDataSource.Create(Connection);
        await PostgresOpsStore.EnsureAsync(_data, default);
        _store = new PostgresOpsStore(_data);
    }

    public async Task DisposeAsync()
    {
        if (_data is not null)
        {
            await _data.DisposeAsync();
        }
    }

    private OpsItem Item(string subject) => OpsItem.Open(_tenant, nameof(DivergenceKind.StatusMismatch), subject, "detail", T0);

    [RequiresInfraFact(5432)]
    public async Task An_item_survives_a_round_trip_with_its_whole_history()
    {
        var item = Item("p1").Assign("ana", "boss", T0.AddMinutes(1)).Value;
        (await _store.TryInsertAsync(item, default)).ShouldBeTrue();

        var read = (await _store.GetAsync(_tenant, item.Id, default))!;

        read.ShouldBe(item, new OpsItemComparer());
        read.History.Select(h => (h.Actor, h.Action)).ShouldBe([("system", "opened"), ("boss", "assigned")]);
        read.Status.ShouldBe(OpsStatus.InProgress);
        read.DueAt.ShouldBe(T0.AddHours(4));
    }

    [RequiresInfraFact(5432)]
    public async Task Inserting_the_same_item_twice_keeps_the_first()
    {
        var item = Item("p1");
        (await _store.TryInsertAsync(item, default)).ShouldBeTrue();

        (await _store.TryInsertAsync(item with { Detail = "second" }, default)).ShouldBeFalse();

        (await _store.GetAsync(_tenant, item.Id, default))!.Detail.ShouldBe("detail");
    }

    [RequiresInfraFact(5432)]
    public async Task A_change_based_on_an_old_version_is_refused()
    {
        var item = Item("p1");
        await _store.TryInsertAsync(item, default);
        var ana = item.Assign("ana", "ana", T0).Value;
        var bob = item.Assign("bob", "bob", T0).Value;

        (await _store.TryReplaceAsync(ana, item.Version, default)).ShouldBeTrue();
        (await _store.TryReplaceAsync(bob, item.Version, default)).ShouldBeFalse();

        (await _store.GetAsync(_tenant, item.Id, default))!.Owner.ShouldBe("ana");
    }

    [RequiresInfraFact(5432)]
    public async Task Two_writers_racing_for_the_same_version_have_exactly_one_winner()
    {
        var item = Item("p1");
        await _store.TryInsertAsync(item, default);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            _store.TryReplaceAsync(item.Assign($"op{i}", $"op{i}", T0).Value, item.Version, default)));

        results.Count(r => r).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Listing_filters_by_tenant_and_status_and_orders_by_deadline()
    {
        var late = OpsItem.Open(_tenant, nameof(DivergenceKind.UnknownAtLedger), "late", "d", T0);
        var soon = OpsItem.Open(_tenant, nameof(DivergenceKind.StatusMismatch), "soon", "d", T0);
        var done = Item("done").Assign("ana", "ana", T0).Value.Resolve("ok", "ana", T0).Value;
        var elsewhere = OpsItem.Open("other-" + _tenant, nameof(DivergenceKind.StatusMismatch), "x", "d", T0);
        foreach (var i in new[] { late, soon, done, elsewhere })
        {
            await _store.TryInsertAsync(i, default);
        }

        // "done" and "soon" share a deadline, so the subject breaks the tie the same way in every store.
        (await _store.ListAsync(_tenant, null, default)).Select(i => i.Subject).ShouldBe(["done", "soon", "late"]);
        (await _store.ListAsync(_tenant, OpsStatus.Open, default)).Select(i => i.Subject).ShouldBe(["soon", "late"]);
        (await _store.ListAsync(_tenant, OpsStatus.Resolved, default)).Select(i => i.Subject).ShouldBe(["done"]);
    }

    private sealed class OpsItemComparer : IEqualityComparer<OpsItem>
    {
        public bool Equals(OpsItem? a, OpsItem? b) =>
            a is not null && b is not null && a.Id == b.Id && a.Status == b.Status && a.Owner == b.Owner && a.Version == b.Version
            && a.DueAt == b.DueAt && a.History.Count == b.History.Count;

        public int GetHashCode(OpsItem obj) => obj.Id.GetHashCode();
    }
}

public class DeadLetterWatcherTests
{
    [RequiresInfraFact(9092)]
    public async Task A_message_that_landed_in_a_dead_letter_topic_becomes_an_item_and_never_exposes_its_payload()
    {
        var source = "ops-src-" + Guid.NewGuid().ToString("N")[..8];
        var dlq = KafkaConsumerOptions.DeadLetterTopicFor(source);
        await KafkaTopics.EnsureAsync(RequiresInfraFactAttribute.KafkaBootstrap, dlq);
        try
        {
            await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("Kafka:BootstrapServers", RequiresInfraFactAttribute.KafkaBootstrap);
                b.UseSetting("Ops:DeadLetterTopics", dlq);
                b.UseSetting("Ops:DeadLetterGroup", "ops-" + Guid.NewGuid().ToString("N")[..8]);
            });
            var client = host.CreateClient();

            using var publisher = new KafkaMessagePublisher(new KafkaOptions(RequiresInfraFactAttribute.KafkaBootstrap, dlq));
            var poison = new OutboxMessage(Guid.NewGuid(), "order.placed.v1", """{"email":"ana@example.com"}""", "k", DateTimeOffset.UtcNow);
            await publisher.PublishAsync(poison, dlq, default, "handler exploded for ana@example.com");

            var item = await Eventually.AsyncValue(async () =>
                (await client.GetFromJsonAsync<IReadOnlyList<OpsItemResponse>>("/ops/items"))!.FirstOrDefault(i => i.Subject == poison.Id.ToString("N")));

            item.Kind.ShouldBe(OpsItem.DeadLetterKind);
            item.Status.ShouldBe("Open");
            (item.DueAt - item.OpenedAt).ShouldBe(TimeSpan.FromHours(24));
            item.Detail.ShouldContain(source);
            item.Detail.ShouldContain("order.placed.v1");
            item.Detail.ShouldNotContain("ana@example.com");
        }
        finally
        {
            await KafkaTopics.DeleteAsync(RequiresInfraFactAttribute.KafkaBootstrap, [dlq]);
        }
    }
}
