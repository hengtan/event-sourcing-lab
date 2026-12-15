using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.TestSupport;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;

namespace Lab.Transfers.IntegrationTests;

public class TransferStreamTests
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Token(string subject, string role, string? tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static TransferStateEvent State(SseMessage message) => JsonSerializer.Deserialize<TransferStateEvent>(message.Data, Json)!;

    private static readonly Dictionary<string, string?> Secured = new()
    {
        ["Auth:SigningKey"] = Settings.SigningKey,
        ["Streams:MaxPerCustomer"] = "2",
    };

    private sealed class HeldDebitGateway(IAccountsGateway inner, Task release) : IAccountsGateway
    {
        public async Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct)
        {
            await release.WaitAsync(ct);
            return await inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);
        }

        public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
            inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
    }

    private static async Task<(TransferHarness Harness, Guid Transfer)> SecuredTransferAsync(Task release)
    {
        var harness = new TransferHarness();
        await harness.StartTransfersAsync(decorate: inner => new HeldDebitGateway(inner, release), extra: Secured);
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        harness.Transfers.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token("customer-1", LabRoles.Service, "default"));
        var id = await harness.StartTransferAsync(from, to, 100m);
        harness.Transfers.DefaultRequestHeaders.Authorization = null;
        return (harness, id);
    }

    [RequiresInfraFact(5432)]
    public async Task The_stream_follows_a_transfer_to_its_terminal_state_and_then_ends()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        var id = await harness.StartTransferAsync(from, to, 300m);

        using var stream = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{id}/stream");

        stream.Status.ShouldBe(HttpStatusCode.OK);
        var seen = new List<SseMessage>();
        SseMessage message;
        do
        {
            message = await stream.NextEventAsync(TimeSpan.FromSeconds(30));
            seen.Add(message);
        }
        while (message.Event == "transfer" && State(message).State is "Running" or "Compensating");

        seen.ShouldAllBe(m => m.Event == "transfer");
        var last = State(seen[^1]);
        last.State.ShouldBe("Completed");
        last.Step.ShouldBe("completed");
        seen.Select(m => long.Parse(m.Id!)).ShouldBe(seen.Select(m => long.Parse(m.Id!)).Order());
        seen.Select(m => m.Id).Distinct().Count().ShouldBe(seen.Count);
        (await stream.NextEventAsync()).Event.ShouldBe("end");
        (await stream.EndedAsync()).ShouldBeTrue();
    }

    [RequiresInfraFact(5432)]
    public async Task A_reconnect_to_a_finished_transfer_gets_only_the_end_when_it_is_caught_up_and_the_state_when_it_is_not()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        var id = await harness.StartTransferAsync(from, to, 50m);
        await Eventually.AsyncValue(async () => await harness.TransferAsync(id) is { Status: "Completed" } t ? t : null, TimeSpan.FromSeconds(30));
        string lastId;
        using (var first = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{id}/stream"))
        {
            lastId = (await first.NextEventAsync()).Id!;
        }

        using var caughtUp = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{id}/stream", lastEventId: lastId);
        using var behind = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{id}/stream", lastEventId: "0");

        (await caughtUp.NextEventAsync()).Event.ShouldBe("end");
        State(await behind.NextEventAsync()).State.ShouldBe("Completed");
    }

    [RequiresInfraFact(5432)]
    public async Task The_stream_demands_a_token_hides_other_tenants_and_caps_open_streams()
    {
        var debit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (harness, id) = await SecuredTransferAsync(debit.Task);
        await using var _ = harness;
        var mine = Token("customer-1", LabRoles.Customer, "default");
        var url = $"/transfers/{id}/stream";

        using var anonymous = await SseReader.OpenAsync(harness.Transfers, url);
        using var foreign = await SseReader.OpenAsync(harness.Transfers, url, Token("customer-2", LabRoles.Customer, "uk"));
        using var neighbour = await SseReader.OpenAsync(harness.Transfers, url, Token("customer-3", LabRoles.Customer, "default"));
        using var unknown = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{Guid.NewGuid()}/stream", mine);
        using var one = await SseReader.OpenAsync(harness.Transfers, url, mine);
        using var two = await SseReader.OpenAsync(harness.Transfers, url, mine);

        anonymous.Status.ShouldBe(HttpStatusCode.Unauthorized);
        foreign.Status.ShouldBe(HttpStatusCode.NotFound);
        neighbour.Status.ShouldBe(HttpStatusCode.NotFound);
        unknown.Status.ShouldBe(HttpStatusCode.NotFound);
        one.Status.ShouldBe(HttpStatusCode.OK);
        two.Status.ShouldBe(HttpStatusCode.OK);
        State(await one.NextEventAsync(TimeSpan.FromSeconds(30))).State.ShouldBe("Running");
        State(await two.NextEventAsync(TimeSpan.FromSeconds(30))).State.ShouldBe("Running");

        using (var three = await SseReader.OpenAsync(harness.Transfers, url, mine))
        {
            three.Status.ShouldBe(HttpStatusCode.TooManyRequests);
            (await three.Response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe("stream.too_many");
        }

        one.Dispose();
        using var four = await Eventually.AsyncValue(async () =>
        {
            var reader = await SseReader.OpenAsync(harness.Transfers, url, mine);
            if (reader.Status == HttpStatusCode.OK)
            {
                return reader;
            }

            reader.Status.ShouldBe(HttpStatusCode.TooManyRequests);
            reader.Dispose();
            return null;
        }, TimeSpan.FromSeconds(30));
        State(await four.NextEventAsync(TimeSpan.FromSeconds(30))).State.ShouldBe("Running");

        debit.SetResult();
        SseMessage last;
        do
        {
            last = await two.NextEventAsync(TimeSpan.FromSeconds(30));
        }
        while (last.Event == "transfer" && State(last).State == "Running");

        State(last).State.ShouldBe("Completed");
        (await two.NextEventAsync()).Event.ShouldBe("end");
    }

    [RequiresInfraFact(5432)]
    public async Task A_transfer_stream_counts_in_the_gauge_until_its_end_and_only_the_live_transitions_record_delivery_latency()
    {
        using var metrics = new MetricRecorder();
        var service = $"transfers-{Guid.NewGuid():N}";
        var debit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(
            decorate: inner => new HeldDebitGateway(inner, debit.Task),
            extra: new Dictionary<string, string?>(Secured) { ["Otel:ServiceName"] = service });
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        harness.Transfers.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token("customer-1", LabRoles.Service, "default"));
        var id = await harness.StartTransferAsync(from, to, 100m);
        harness.Transfers.DefaultRequestHeaders.Authorization = null;

        using var stream = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{id}/stream", Token("customer-1", LabRoles.Customer, "default"));
        State(await stream.NextEventAsync(TimeSpan.FromSeconds(30))).State.ShouldBe("Running");
        metrics.Sum("lab.sse.open_streams", "service", service).ShouldBe(1);
        var opened = metrics.Of("lab.sse.open_streams", "service", service)[0];
        opened.Tags["stream"].ShouldBe("transfer");
        opened.Tags["tenant"].ShouldBe("default");
        metrics.Of("lab.sse.delivery_latency", "service", service).ShouldBeEmpty();

        debit.SetResult();
        SseMessage last;
        do
        {
            last = await stream.NextEventAsync(TimeSpan.FromSeconds(30));
        }
        while (last.Event == "transfer" && State(last).State == "Running");

        State(last).State.ShouldBe("Completed");
        (await stream.NextEventAsync()).Event.ShouldBe("end");
        await Eventually.Satisfies(() => Task.FromResult(metrics.Sum("lab.sse.open_streams", "service", service)), n => n == 0);
        var delivered = metrics.Of("lab.sse.delivery_latency", "service", service);
        delivered.ShouldNotBeEmpty();
        delivered.ShouldAllBe(s => (string?)s.Tags["stream"] == "transfer" && s.Value >= 0 && s.Value < 30);
    }
}
