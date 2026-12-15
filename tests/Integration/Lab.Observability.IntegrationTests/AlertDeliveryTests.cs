using System.Net.Http.Json;
using Lab.AlertSink.Api;
using Lab.TestSupport;

namespace Lab.Observability.IntegrationTests;

/// <summary>
/// Fires synthetic alerts straight into the Alertmanager of the observability profile and reads what reached the webhook receiver.
/// Each test uses its own job label, so runs do not see each other's alerts. Run <c>make up-tracing</c> first.
/// </summary>
public sealed class AlertDeliveryTests : IDisposable
{
    public const int AlertmanagerPort = 9094;
    public const int AlertSinkPort = 5093;

    private readonly HttpClient alertmanager = new() { BaseAddress = new Uri($"http://localhost:{AlertmanagerPort}") };
    private readonly HttpClient sink = new() { BaseAddress = new Uri($"http://localhost:{AlertSinkPort}") };
    private readonly string job = $"synthetic-{Guid.NewGuid():N}";

    public void Dispose()
    {
        alertmanager.Dispose();
        sink.Dispose();
    }

    private Task FireAsync(params (string Name, string? Severity, string Instance, DateTimeOffset? EndsAt)[] alerts) => FireForAsync(job, alerts);

    private async Task FireForAsync(string forJob, params (string Name, string? Severity, string Instance, DateTimeOffset? EndsAt)[] alerts)
    {
        var body = alerts.Select(a =>
        {
            var labels = new Dictionary<string, string> { ["alertname"] = a.Name, ["job"] = forJob, ["instance"] = a.Instance };
            if (a.Severity is not null)
            {
                labels["severity"] = a.Severity;
            }

            return new Dictionary<string, object>
            {
                ["labels"] = labels,
                ["annotations"] = new Dictionary<string, string> { ["summary"] = $"{a.Name} on {a.Instance}" },
                ["startsAt"] = DateTimeOffset.UtcNow.AddMinutes(-1),
                ["endsAt"] = a.EndsAt ?? DateTimeOffset.UtcNow.AddMinutes(10),
            };
        });
        (await alertmanager.PostAsJsonAsync("/api/v2/alerts", body)).EnsureSuccessStatusCode();
    }

    private Task<List<ReceivedAlert>> MineAsync() => OfAsync(job);

    private async Task<List<ReceivedAlert>> OfAsync(string ofJob) =>
        [.. (await sink.GetFromJsonAsync<List<ReceivedAlert>>("/alerts"))!.Where(a => a.Job == ofJob)];

    private async Task<List<ReceivedAlert>> WaitForAsync(Func<List<ReceivedAlert>, bool> done, TimeSpan timeout)
    {
        List<ReceivedAlert> mine = [];
        await Eventually.Satisfies(async () => mine = await MineAsync(), done, timeout);
        return mine;
    }

    [RequiresInfraFact(AlertmanagerPort, AlertSinkPort)]
    public async Task A_critical_alert_reaches_the_page_route_and_two_instances_arrive_grouped_in_one_delivery()
    {
        await FireAsync(("LabSyntheticCritical", "critical", "a", null), ("LabSyntheticCritical", "critical", "b", null));

        var mine = await WaitForAsync(m => m.Count >= 2, TimeSpan.FromSeconds(30));

        mine.Count.ShouldBe(2);
        mine.ShouldAllBe(a => a.Route == "page" && a.Receiver == "sink-page" && a.Status == "firing" && a.Severity == "critical");
        mine.Select(a => a.Delivery).Distinct().Count().ShouldBe(1);
        mine.Select(a => a.Summary).Order().ShouldBe(["LabSyntheticCritical on a", "LabSyntheticCritical on b"]);
    }

    [RequiresInfraFact(AlertmanagerPort, AlertSinkPort)]
    public async Task A_warning_and_an_alert_without_severity_go_to_the_ticket_route()
    {
        await FireAsync(("LabSyntheticWarning", "warning", "a", null), ("LabSyntheticUnlabelled", null, "a", null));

        var mine = await WaitForAsync(m => m.Count >= 2, TimeSpan.FromSeconds(30));

        mine.Select(a => a.Name).Order().ShouldBe(["LabSyntheticUnlabelled", "LabSyntheticWarning"]);
        mine.ShouldAllBe(a => a.Route == "ticket" && a.Receiver == "sink-ticket");
        mine.Select(a => a.Delivery).Distinct().Count().ShouldBe(2);
    }

    /// <summary>
    /// The inhibitor learns about a source alert asynchronously, and a synthetic alert that started a minute ago skips the group wait.
    /// So the source fires first and is seen at the receiver, the same order as a real outage, before the target fires.
    /// </summary>
    [RequiresInfraFact(AlertmanagerPort, AlertSinkPort)]
    public async Task A_silent_service_inhibits_its_own_error_rate_alert_but_not_another_jobs()
    {
        var otherJob = job + "-other";
        await FireAsync(("ServiceSilent", "critical", "a", null));
        await WaitForAsync(m => m.Any(a => a.Name == "ServiceSilent"), TimeSpan.FromSeconds(30));

        await FireAsync(("HighServerErrorRate", "critical", "a", null));
        await FireForAsync(otherJob, ("HighServerErrorRate", "critical", "a", null));
        await Eventually.Satisfies(() => OfAsync(otherJob), m => m.Any(a => a.Name == "HighServerErrorRate"), TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(12));

        var mine = await MineAsync();
        mine.Select(a => a.Name).Distinct().ShouldBe(["ServiceSilent"]);
    }

    /// <summary>
    /// Alertmanager only sends a resolved notice for an alert it recorded as notified, and it records that just after the webhook call
    /// returns. Resolving in the same instant can race that write, so the test waits a moment, as a real alert would.
    /// </summary>
    [RequiresInfraFact(AlertmanagerPort, AlertSinkPort)]
    public async Task An_alert_that_ends_is_delivered_again_as_resolved()
    {
        await FireAsync(("LabSyntheticResolves", "warning", "a", null));
        await WaitForAsync(m => m.Any(a => a.Status == "firing"), TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(3));

        await FireAsync(("LabSyntheticResolves", "warning", "a", DateTimeOffset.UtcNow));

        var mine = await WaitForAsync(m => m.Any(a => a.Status == "resolved"), TimeSpan.FromSeconds(75));
        mine.Last().Status.ShouldBe("resolved");
        mine.Last().Route.ShouldBe("ticket");
    }
}
