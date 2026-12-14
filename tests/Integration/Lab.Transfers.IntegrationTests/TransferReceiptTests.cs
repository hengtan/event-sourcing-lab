using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.TestSupport;
using Lab.Transfers.Contracts;
using Lab.Transfers.Host;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Lab.Transfers.IntegrationTests;

public class TransferReceiptTests
{
    private static readonly AuthSettings Settings = new(new string('r', 48));

    private static string Token(string subject, string role, string? tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static Dictionary<string, string?> Secured(int readPermit = 600) => new()
    {
        ["Auth:SigningKey"] = Settings.SigningKey,
        ["RateLimit:Global:Permit"] = readPermit.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static async Task<HttpResponseMessage> PostAsync(TransferHarness harness, Guid from, Guid to, Guid key, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/transfers") { Content = JsonContent.Create(new StartTransferRequest(from, to, 1m)) };
        request.Headers.Add("Idempotency-Key", key.ToString());
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await harness.Transfers.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetAsync(TransferHarness harness, string url, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await harness.Transfers.SendAsync(request);
    }

    private static async Task<string> CodeOf(HttpResponseMessage response) => (await StartedAsync(response)).ReceiptCode.ShouldNotBeNull();

    private static async Task<TransferResponse> StartedAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return (await response.Content.ReadFromJsonAsync<TransferResponse>())!;
    }

    [RequiresInfraFact(5432)]
    public async Task A_retry_with_the_same_idempotency_key_gets_the_same_code_and_one_receipt()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);
        var key = Guid.NewGuid();

        var started = await StartedAsync(await PostAsync(harness, from, to, key));
        var first = started.ReceiptCode.ShouldNotBeNull();
        var retried = await CodeOf(await PostAsync(harness, from, to, key));

        retried.ShouldBe(first);
        ReceiptCodes.IsWellFormed(first).ShouldBeTrue();
        (await harness.TransferAsync(started.TransferId))!.ReceiptCode.ShouldBe(first);
        (await harness.CountAsync("transfer_receipts")).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Concurrent_requests_and_concurrent_retries_get_one_unique_code_per_transfer_with_no_gaps()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var store = harness.TransferServices.GetRequiredService<ReceiptStore>();
        var ids = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToList();

        var requests = ids.Concat(ids).Concat(ids).ToArray();
        var issued = new string?[requests.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, requests.Length), new ParallelOptions { MaxDegreeOfParallelism = 12 }, async (i, ct) =>
            issued[i] = await store.AssignAsync(requests[i], "default", "customer-1", ct));

        var byId = ids.Zip(issued.Take(ids.Count)).ToDictionary(p => p.First, p => p.Second);
        for (var i = 0; i < issued.Length; i++)
        {
            issued[i].ShouldBe(byId[ids[i % ids.Count]]);
        }

        byId.Values.Distinct(StringComparer.Ordinal).Count().ShouldBe(ids.Count);
        (await harness.CountAsync("transfer_receipts")).ShouldBe(ids.Count);
        (await SequencesAsync(harness)).ShouldBe(Enumerable.Range(1, ids.Count).Select(i => (long)i));
    }

    [RequiresInfraFact(5432)]
    public async Task A_code_already_taken_is_skipped_and_the_next_sequence_is_used()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var codes = harness.TransferServices.GetRequiredService<ReceiptCodes>();
        var store = harness.TransferServices.GetRequiredService<ReceiptStore>();
        var taken = codes.Encode("default", 1);
        await ExecuteAsync(harness,
            "INSERT INTO transfer_receipts (transfer_id, tenant, owner, sequence, code, issued_at) VALUES (@id, 'default', 'someone', 999, @code, now())",
            ("id", Guid.NewGuid()), ("code", taken));

        var code = await store.AssignAsync(Guid.NewGuid(), "default", "customer-1", CancellationToken.None);

        code.ShouldBe(codes.Encode("default", 2));
        code.ShouldNotBe(taken);
    }

    [RequiresInfraFact(5432)]
    public async Task Only_the_owner_in_its_tenant_can_look_a_code_up_and_everyone_else_gets_404()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Secured());
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);
        var key = Guid.NewGuid();
        var started = await StartedAsync(await PostAsync(harness, from, to, key, Token("alice", LabRoles.Service, "default")));
        var code = started.ReceiptCode.ShouldNotBeNull();
        var transferId = started.TransferId;
        var ukCode = await CodeOf(await PostAsync(harness, from, to, Guid.NewGuid(), Token("alice", LabRoles.Service, "uk")));
        var alice = Token("alice", LabRoles.Customer, "default");

        var mine = await GetAsync(harness, $"/receipts/{code}", alice);
        mine.StatusCode.ShouldBe(HttpStatusCode.OK);
        var receipt = (await mine.Content.ReadFromJsonAsync<ReceiptResponse>())!;
        receipt.Code.ShouldBe(code);
        receipt.TransferId.ShouldBe(transferId);
        receipt.FromAccountId.ShouldBe(from);
        receipt.Amount.ShouldBe(1m);

        (await GetAsync(harness, $"/receipts/{code}", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await GetAsync(harness, $"/receipts/{code}", Token("bob", LabRoles.Customer, "default"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, $"/receipts/{code}", Token("alice", LabRoles.Customer, "uk"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, $"/receipts/{ukCode}", alice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, $"/receipts/{ukCode}", Token("alice", LabRoles.Customer, "uk"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetAsync(harness, "/receipts/TRF-zzzzzzzz", alice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, "/receipts/not-a-code", alice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, $"/receipts/{code.ToLowerInvariant()}", alice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var notFound = await (await GetAsync(harness, $"/receipts/{code}", Token("bob", LabRoles.Customer, "default"))).Content.ReadFromJsonAsync<JsonElement>();
        notFound.GetProperty("title").GetString().ShouldBe("receipt.not_found");
        notFound.GetRawText().ShouldNotContain(transferId.ToString());

        var replayedElsewhere = await PostAsync(harness, from, to, key, Token("bob", LabRoles.Service, "uk"));
        var bobsOwn = (await replayedElsewhere.Content.ReadFromJsonAsync<TransferResponse>())!;
        bobsOwn.TransferId.ShouldNotBe(transferId);
        bobsOwn.ReceiptCode.ShouldNotBe(code);

        var asBob = await GetAsync(harness, $"/transfers/{transferId}", Token("bob", LabRoles.Customer, "default"));
        asBob.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await asBob.Content.ReadAsStringAsync()).ShouldNotContain(from.ToString());
        var asAlice = await GetAsync(harness, $"/transfers/{transferId}", alice);
        (await asAlice.Content.ReadFromJsonAsync<TransferResponse>())!.ReceiptCode.ShouldBe(code);
    }

    [RequiresInfraFact(5432)]
    public async Task The_lookup_draws_from_the_same_read_limit_as_every_other_route()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Secured(readPermit: 3));
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);
        var code = await CodeOf(await PostAsync(harness, from, to, Guid.NewGuid(), Token("carol", LabRoles.Service, "default")));
        var carol = Token("carol", LabRoles.Customer, "default");

        for (var i = 0; i < 3; i++)
        {
            (await GetAsync(harness, $"/receipts/{code}", carol)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var limited = await GetAsync(harness, $"/receipts/{code}", carol);
        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.ShouldNotBeNull();
    }

    private static async Task<IReadOnlyList<long>> SequencesAsync(TransferHarness harness)
    {
        await using var command = harness.TransferServices.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT sequence FROM transfer_receipts ORDER BY sequence");
        await using var reader = await command.ExecuteReaderAsync();
        var sequences = new List<long>();
        while (await reader.ReadAsync())
        {
            sequences.Add(reader.GetInt64(0));
        }

        return sequences;
    }

    private static async Task ExecuteAsync(TransferHarness harness, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = harness.TransferServices.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
