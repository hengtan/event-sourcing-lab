using System.Net;
using System.Net.Http.Json;
using Lab.AlertSink.Api;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Observability.IntegrationTests;

public sealed class AlertSinkTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static object Payload(string receiver, string groupKey, params string[] instances) => new
    {
        receiver,
        groupKey,
        status = "firing",
        alerts = instances.Select(i => new
        {
            status = "firing",
            labels = new Dictionary<string, string> { ["alertname"] = "OutboxStuck", ["job"] = "sink-test", ["severity"] = "critical", ["instance"] = i },
            annotations = new Dictionary<string, string> { ["summary"] = $"stuck on {i}" },
        }),
    };

    [Fact]
    public async Task Alerts_sent_in_one_webhook_call_share_a_delivery_and_a_second_call_gets_the_next_one()
    {
        using var client = factory.CreateClient();
        (await client.DeleteAsync(new Uri("/alerts", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await client.PostAsJsonAsync("/alerts?route=page", Payload("sink-page", "{}:{alertname=\"OutboxStuck\"}", "a", "b"))).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await client.PostAsJsonAsync("/alerts?route=page", Payload("sink-page", "{}:{alertname=\"OutboxStuck\"}", "c"))).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var received = await client.GetFromJsonAsync<List<ReceivedAlert>>("/alerts");
        received!.Count.ShouldBe(3);
        received.Select(a => a.Route).Distinct().ShouldBe(["page"]);
        received.Select(a => a.Receiver).Distinct().ShouldBe(["sink-page"]);
        received.Select(a => a.GroupKey).Distinct().ShouldBe(["{}:{alertname=\"OutboxStuck\"}"]);
        received[0].Delivery.ShouldBe(received[1].Delivery);
        received[2].Delivery.ShouldBe(received[0].Delivery + 1);
        received.Select(a => a.Summary).ShouldBe(["stuck on a", "stuck on b", "stuck on c"]);
    }
}
