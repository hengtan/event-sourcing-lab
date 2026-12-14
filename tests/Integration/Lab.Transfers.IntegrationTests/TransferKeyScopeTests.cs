using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.TestSupport;
using Lab.Sagas;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;
using Lab.Transfers.Host;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Transfers.IntegrationTests;

public class TransferKeyScopeTests
{
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private static string Token(string subject, string role, string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static Dictionary<string, string?> Secured() => new() { ["Auth:SigningKey"] = Settings.SigningKey };

    private static async Task<HttpResponseMessage> PostAsync(TransferHarness harness, Guid from, Guid to, decimal amount, Guid key, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/transfers") { Content = JsonContent.Create(new StartTransferRequest(from, to, amount)) };
        request.Headers.Add("Idempotency-Key", key.ToString());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await harness.Transfers.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetAsync(TransferHarness harness, string url, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await harness.Transfers.SendAsync(request);
    }

    private static async Task<TransferResponse> AcceptedAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return (await response.Content.ReadFromJsonAsync<TransferResponse>())!;
    }

    private static async Task SameKeyTwoCallersAsync(string aliceTenant, string bobTenant)
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Secured());
        var aliceFrom = await harness.OpenAccountAsync(100m);
        var aliceTo = await harness.OpenAccountAsync(0m);
        var bobFrom = await harness.OpenAccountAsync(100m);
        var bobTo = await harness.OpenAccountAsync(0m);
        var key = Guid.NewGuid();
        var aliceWrites = Token("alice", LabRoles.Service, aliceTenant);
        var bobWrites = Token("bob", LabRoles.Service, bobTenant);
        var bobReads = Token("bob", LabRoles.Customer, bobTenant);

        var alice = await AcceptedAsync(await PostAsync(harness, aliceFrom, aliceTo, 30m, key, aliceWrites));
        var bob = await AcceptedAsync(await PostAsync(harness, bobFrom, bobTo, 7m, key, bobWrites));

        bob.TransferId.ShouldNotBe(alice.TransferId);
        bob.FromAccountId.ShouldBe(bobFrom);
        bob.ToAccountId.ShouldBe(bobTo);
        bob.Amount.ShouldBe(7m);
        bob.ReceiptCode.ShouldNotBeNull();
        bob.ReceiptCode.ShouldNotBe(alice.ReceiptCode);
        (await harness.CountAsync("sagas")).ShouldBe(2);

        var aliceAgain = await AcceptedAsync(await PostAsync(harness, aliceFrom, aliceTo, 30m, key, aliceWrites));
        var bobAgain = await AcceptedAsync(await PostAsync(harness, bobFrom, bobTo, 7m, key, bobWrites));
        aliceAgain.TransferId.ShouldBe(alice.TransferId);
        aliceAgain.ReceiptCode.ShouldBe(alice.ReceiptCode);
        bobAgain.TransferId.ShouldBe(bob.TransferId);
        bobAgain.ReceiptCode.ShouldBe(bob.ReceiptCode);
        (await harness.CountAsync("sagas")).ShouldBe(2);

        (await GetAsync(harness, $"/transfers/{alice.TransferId}", bobReads)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (var stream = await SseReader.OpenAsync(harness.Transfers, $"/transfers/{alice.TransferId}/stream", bobReads))
        {
            stream.Status.ShouldBe(HttpStatusCode.NotFound);
        }

        (await GetAsync(harness, $"/receipts/{alice.ReceiptCode}", bobReads)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var mine = await GetAsync(harness, $"/transfers/{bob.TransferId}", bobReads);
        mine.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await mine.Content.ReadFromJsonAsync<TransferResponse>())!.ReceiptCode.ShouldBe(bob.ReceiptCode);

        await Eventually.Satisfies(() => harness.LedgerAsync(bobTo), a => a.Balance == 7m, TimeSpan.FromSeconds(30));
        await Eventually.Satisfies(() => harness.LedgerAsync(aliceTo), a => a.Balance == 30m, TimeSpan.FromSeconds(30));
        (await harness.LedgerAsync(bobFrom)).Balance.ShouldBe(93m);
        (await harness.LedgerAsync(aliceFrom)).Balance.ShouldBe(70m);
    }

    [RequiresInfraFact(5432)]
    public Task A_key_another_tenant_already_used_starts_an_independent_transfer_and_never_shows_the_other_one() =>
        SameKeyTwoCallersAsync("default", "uk");

    [RequiresInfraFact(5432)]
    public Task A_key_another_customer_of_the_tenant_already_used_starts_an_independent_transfer_and_never_shows_the_other_one() =>
        SameKeyTwoCallersAsync("default", "default");

    [RequiresInfraFact(5432)]
    public async Task A_transfer_stored_under_the_bare_key_before_the_fix_still_answers_its_own_retries_and_nobody_else()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Secured());
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);
        var key = Guid.NewGuid();
        var orphan = Guid.NewGuid();
        var orchestrator = harness.TransferServices.GetRequiredService<SagaOrchestrator<TransferContext>>();
        await harness.TransferServices.GetRequiredService<ReceiptStore>().AssignAsync(key, "default", "alice", CancellationToken.None);
        await orchestrator.StartAsync(key, new TransferContext(key, from, to, 5m, "default"), CancellationToken.None);
        await orchestrator.StartAsync(orphan, new TransferContext(orphan, from, to, 5m, "default"), CancellationToken.None);
        var alice = Token("alice", LabRoles.Customer, "default");
        var bob = Token("bob", LabRoles.Customer, "default");

        var retried = await AcceptedAsync(await PostAsync(harness, from, to, 5m, key, Token("alice", LabRoles.Service, "default")));
        retried.TransferId.ShouldBe(key);
        retried.ReceiptCode.ShouldNotBeNull();
        (await harness.CountAsync("sagas")).ShouldBe(2);

        var other = await AcceptedAsync(await PostAsync(harness, from, to, 5m, key, Token("bob", LabRoles.Service, "default")));
        other.TransferId.ShouldNotBe(key);
        (await harness.CountAsync("sagas")).ShouldBe(3);

        (await GetAsync(harness, $"/transfers/{key}", alice)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetAsync(harness, $"/transfers/{key}", bob)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, $"/transfers/{orphan}", alice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(harness, $"/transfers/{orphan}", Token("ops", LabRoles.Service, "default"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetAsync(harness, $"/transfers/{orphan}", Token("ops", LabRoles.Service, "uk"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
