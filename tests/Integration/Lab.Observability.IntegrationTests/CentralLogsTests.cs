using System.Text.Json;
using Lab.TestSupport;

namespace Lab.Observability.IntegrationTests;

/// <summary>
/// Sends a request with a known correlation id to a service running in the compose stack and finds its log line in Loki, which only
/// works if the service writes the id into the line, Alloy ships the container's output and Loki indexes it.
/// Run <c>make up-tracing</c> and any Lab.Web service; the probe defaults to Identity on port 5088 (<c>OBSERVABILITY_PROBE_URL</c> overrides it).
/// </summary>
public sealed class CentralLogsTests : IDisposable
{
    public const int LokiPort = 3110;
    public const int IdentityPort = 5088;

    private readonly HttpClient loki = new() { BaseAddress = new Uri($"http://localhost:{LokiPort}") };
    private readonly HttpClient service = new()
    {
        BaseAddress = new Uri(Environment.GetEnvironmentVariable("OBSERVABILITY_PROBE_URL") ?? $"http://localhost:{IdentityPort}"),
    };

    public void Dispose()
    {
        loki.Dispose();
        service.Dispose();
    }

    private sealed record LogLine(IReadOnlyDictionary<string, string> Labels, string Line);

    private async Task<List<LogLine>> SearchAsync(string logql)
    {
        var end = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds() * 1_000_000;
        var start = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds() * 1_000_000;
        var url = $"/loki/api/v1/query_range?query={Uri.EscapeDataString(logql)}&start={start}&end={end}&limit=20&direction=backward";
        using var doc = JsonDocument.Parse(await loki.GetStringAsync(new Uri(url, UriKind.Relative)));
        List<LogLine> lines = [];
        foreach (var stream in doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray())
        {
            var labels = stream.GetProperty("stream").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
            lines.AddRange(stream.GetProperty("values").EnumerateArray().Select(v => new LogLine(labels, v[1].GetString()!)));
        }

        return lines;
    }

    private async Task<string> ProbeAsync(string path)
    {
        var correlation = $"loki-probe-{Guid.NewGuid():N}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add("X-Correlation-Id", correlation);
        using var response = await service.SendAsync(request);
        response.Headers.GetValues("X-Correlation-Id").Single().ShouldBe(correlation);
        return correlation;
    }

    [RequiresInfraFact(LokiPort, IdentityPort)]
    public async Task A_request_log_is_found_in_loki_by_its_correlation_id_with_the_service_label_the_id_in_the_json_and_a_trace_id()
    {
        var correlation = await ProbeAsync($"/observability-probe/{Guid.NewGuid():N}");

        List<LogLine> found = [];
        await Eventually.Satisfies(async () => found = await SearchAsync($"{{service=~\".+\"}} |= \"{correlation}\""), l => l.Count > 0, TimeSpan.FromSeconds(60));

        var hit = found.ShouldHaveSingleItem();
        hit.Labels["service"].ShouldNotBeNullOrWhiteSpace();
        hit.Labels["level"].ShouldBe("Information");
        using var json = JsonDocument.Parse(hit.Line);
        json.RootElement.GetProperty("Category").GetString().ShouldBe("Lab.Web.Requests");
        json.RootElement.GetProperty("State").GetProperty("CorrelationId").GetString().ShouldBe(correlation);
        json.RootElement.GetProperty("State").GetProperty("Route").GetString().ShouldBe("unmatched");
        json.RootElement.GetProperty("Scopes").EnumerateArray()
            .Any(s => s.TryGetProperty("CorrelationId", out var id) && id.GetString() == correlation).ShouldBeTrue();
        json.RootElement.GetProperty("Message").GetString()!.ShouldNotContain("observability-probe");
        json.RootElement.GetProperty("Scopes").EnumerateArray()
            .Any(s => s.TryGetProperty("TraceId", out var trace) && trace.GetString()!.Length == 32).ShouldBeTrue();
    }

    [RequiresInfraFact(LokiPort, IdentityPort)]
    public async Task The_json_parser_in_logql_filters_by_the_correlation_id_field_and_not_only_by_text()
    {
        var correlation = await ProbeAsync("/observability-probe");

        List<LogLine> found = [];
        await Eventually.Satisfies(
            async () => found = await SearchAsync($"{{service=~\".+\"}} | json | State_CorrelationId=\"{correlation}\""),
            l => l.Count > 0, TimeSpan.FromSeconds(60));

        found.ShouldHaveSingleItem().Line.ShouldContain(correlation);
    }
}
