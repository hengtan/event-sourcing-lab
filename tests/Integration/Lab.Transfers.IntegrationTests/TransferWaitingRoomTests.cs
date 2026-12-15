using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.SharedKernel;
using Lab.TestSupport;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;

namespace Lab.Transfers.IntegrationTests;

public class TransferWaitingRoomTests
{
    private sealed class HeldCreditGateway(IAccountsGateway inner, Task open) : IAccountsGateway
    {
        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
            inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);

        public async Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null)
        {
            await open.WaitAsync(ct);
            return await inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
        }
    }

    private static Task<HttpResponseMessage> PostAsync(TransferHarness harness, Guid from, Guid to, Guid? key, string? token) =>
        PostAsync(harness.Transfers, from, to, key, token);

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Guid from, Guid to, Guid? key, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/transfers") { Content = JsonContent.Create(new StartTransferRequest(from, to, 10m)) };
        if (key is { } id)
        {
            request.Headers.Add("Idempotency-Key", id.ToString());
        }

        if (token is not null)
        {
            request.Headers.Add("Queue-Token", token);
        }

        return await client.SendAsync(request);
    }

    private static Task<WaitingRoomTicketResponse?> TicketAsync(TransferHarness harness, string token) => TicketAsync(harness.Transfers, token);

    private static async Task<WaitingRoomTicketResponse?> TicketAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/transfers/waiting-room");
        request.Headers.Add("Queue-Token", token);
        var response = await client.SendAsync(request);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<WaitingRoomTicketResponse>() : null;
    }

    [RequiresInfraFact(5432)]
    public async Task At_capacity_a_transfer_waits_in_line_cannot_skip_it_and_once_released_starts_exactly_once()
    {
        var open = new TaskCompletionSource();
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new HeldCreditGateway(real, open.Task), new Dictionary<string, string?>
        {
            ["Transfers:Admission:MaxInFlight"] = "1",
            ["Transfers:Admission:MaxInFlightPerTenant"] = "0",
            ["Transfers:WaitingRoom:Enabled"] = "true",
            ["Transfers:WaitingRoom:ReleaseIntervalMs"] = "100",
        });
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        (await PostAsync(harness, from, to, Guid.NewGuid(), null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var key = Guid.NewGuid();

        var queued = await PostAsync(harness, from, to, key, null);

        queued.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        queued.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(2));
        var body = await queued.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe("transfer_queued");
        body.GetProperty("position").GetInt32().ShouldBe(1);
        var token = body.GetProperty("queueToken").GetString()!;
        (await TicketAsync(harness, token))!.State.ShouldBe("waiting");

        (await PostAsync(harness, from, to, key, token)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await PostAsync(harness, from, to, null, token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await harness.CountAsync("sagas")).ShouldBe(1);

        open.SetResult();
        await Eventually.AsyncValue(async () => await TicketAsync(harness, token) is { State: "released" } t ? t : null, TimeSpan.FromSeconds(30));
        (await PostAsync(harness, from, to, Guid.NewGuid(), token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var started = await PostAsync(harness, from, to, key, token);
        var repeated = await PostAsync(harness, from, to, key, token);

        started.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        repeated.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var transferId = (await started.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId;
        (await repeated.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId.ShouldBe(transferId);
        (await harness.CountAsync("sagas")).ShouldBe(2);
        await Eventually.AsyncValue(async () => await harness.TransferAsync(transferId) is { Status: "Completed" } t ? t : null, TimeSpan.FromSeconds(30));
        (await harness.LedgerAsync(from)).Balance.ShouldBe(980m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(20m);
    }

    [RequiresInfraFact(5432, 6379)]
    public async Task Two_replicas_on_one_redis_share_the_line_so_a_token_from_one_is_polled_and_used_on_the_other()
    {
        var open = new TaskCompletionSource();
        var shared = new Dictionary<string, string?>
        {
            ["Transfers:Admission:MaxInFlight"] = "1",
            ["Transfers:Admission:MaxInFlightPerTenant"] = "0",
            ["Transfers:WaitingRoom:Enabled"] = "true",
            ["Transfers:WaitingRoom:ReleaseIntervalMs"] = "100",
            ["Transfers:WaitingRoom:Redis"] = RequiresInfraFactAttribute.RedisConnection,
            ["Transfers:WaitingRoom:RedisPrefix"] = $"lab:test:waiting-room:{Guid.NewGuid():N}",
            ["Transfers:WaitingRoom:SigningKey"] = new string('q', 48),
        };
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new HeldCreditGateway(real, open.Task), shared);
        var peer = await harness.StartPeerAsync(real => new HeldCreditGateway(real, open.Task), shared);
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        (await PostAsync(harness.Transfers, from, to, Guid.NewGuid(), null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var firstKey = Guid.NewGuid();
        var secondKey = Guid.NewGuid();

        var first = await (await PostAsync(peer, from, to, firstKey, null)).Content.ReadFromJsonAsync<JsonElement>();
        var second = await (await PostAsync(harness.Transfers, from, to, secondKey, null)).Content.ReadFromJsonAsync<JsonElement>();

        first.GetProperty("title").GetString().ShouldBe("transfer_queued");
        first.GetProperty("position").GetInt32().ShouldBe(1);
        second.GetProperty("position").GetInt32().ShouldBe(2);
        var token = first.GetProperty("queueToken").GetString()!;
        (await TicketAsync(harness.Transfers, token))!.ShouldSatisfyAllConditions(t => t.State.ShouldBe("waiting"), t => t.Queued.ShouldBe(2));
        (await PostAsync(harness.Transfers, from, to, firstKey, token)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await harness.CountAsync("sagas")).ShouldBe(1);

        open.SetResult();
        await Eventually.AsyncValue(async () => await TicketAsync(peer, token) is { State: "released" } t ? t : null, TimeSpan.FromSeconds(30));
        (await PostAsync(peer, from, to, Guid.NewGuid(), token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var started = await PostAsync(harness.Transfers, from, to, firstKey, token);
        var repeated = await PostAsync(peer, from, to, firstKey, token);

        started.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        repeated.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var transferId = (await started.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId;
        (await repeated.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId.ShouldBe(transferId);
        await Eventually.AsyncValue(async () => await harness.TransferAsync(transferId) is { Status: "Completed" } t ? t : null, TimeSpan.FromSeconds(30));
        (await harness.CountAsync("sagas")).ShouldBe(2);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(980m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(20m);
    }

    [RequiresInfraFact(5432)]
    public async Task A_forged_token_is_refused_and_the_status_endpoint_needs_the_header()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: new Dictionary<string, string?> { ["Transfers:WaitingRoom:Enabled"] = "true" });

        using var forged = new HttpRequestMessage(HttpMethod.Get, "/transfers/waiting-room");
        forged.Headers.Add("Queue-Token", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        var refused = await harness.Transfers.SendAsync(forged);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe("queue_token_invalid");
        (await harness.Transfers.GetAsync("/transfers/waiting-room")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
