using System.Net;
using System.Net.Http.Json;
using Lab.Banking;
using Lab.FakeBank.Api;
using Lab.Ledger.Contracts;

namespace Lab.Ledger.IntegrationTests;

/// <summary>The whole loop with two real hosts: a webhook is lost, reconciliation finds it, a person takes it, and the late webhook heals it.</summary>
public class ReconciliationApiTests
{
    private static Task<HttpResponseMessage> Post<T>(BankLab lab, string url, T body, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return lab.Ledger.SendAsync(request);
    }

    private static async Task<ReconciliationResponse> Reconcile(BankLab lab)
    {
        var response = await Post(lab, "/ops/reconciliations", new RunReconciliationRequest("GBP"));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<ReconciliationResponse>())!;
    }

    private static async Task<IReadOnlyList<OpsItemResponse>> Items(BankLab lab, string? status = null) =>
        (await lab.Ledger.GetFromJsonAsync<IReadOnlyList<OpsItemResponse>>(status is null ? "/ops/items" : $"/ops/items?status={status}"))!;

    [Fact]
    public async Task A_lost_webhook_is_found_worked_by_a_person_and_heals_when_the_webhook_finally_arrives()
    {
        await using var lab = new BankLab();
        await lab.Chaos(new ChaosSettings { WebhookFailRate = 1.0, SettleDelayMs = 150 });
        var customer = Guid.NewGuid();
        await lab.Fund(customer, 1_000_00);
        var payout = await lab.Request(customer, 300_00);
        (await lab.Get(payout.PayoutId)).Status.ShouldNotBe("Settled");
        await Task.Delay(400);
        await lab.Flush();
        (await lab.Get(payout.PayoutId)).Status.ShouldNotBe("Settled");

        var found = await Reconcile(lab);

        found.Divergences.ShouldHaveSingleItem().Kind.ShouldBe("StatusMismatch");
        found.Divergences[0].Subject.ShouldBe(payout.PayoutId.ToString("N"));
        found.Opened.ShouldBe(1);
        (await Reconcile(lab)).Opened.ShouldBe(0);
        var item = (await Items(lab)).ShouldHaveSingleItem();
        item.Status.ShouldBe("Open");
        item.Owner.ShouldBeNull();
        (item.DueAt - item.OpenedAt).ShouldBe(TimeSpan.FromHours(4));

        var early = await Post(lab, $"/ops/items/{item.Id}/resolve", new ResolveOpsItemRequest("closing without owning"));
        early.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await early.Content.ReadAsStringAsync()).ShouldContain("ops.needs_owner");

        var taken = await Post(lab, $"/ops/items/{item.Id}/assign", new AssignOpsItemRequest("ana"));
        taken.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await taken.Content.ReadFromJsonAsync<OpsItemResponse>())!.Status.ShouldBe("InProgress");

        await lab.Chaos(new ChaosSettings { WebhookFailRate = 0, SettleDelayMs = 150 });
        (await lab.Flush()).ShouldBeGreaterThan(0);
        (await lab.Get(payout.PayoutId)).Status.ShouldBe("Settled");

        var healed = await Reconcile(lab);

        healed.Divergences.ShouldBeEmpty();
        healed.AutoResolved.ShouldBe(1);
        var closed = (await Items(lab)).ShouldHaveSingleItem();
        closed.Status.ShouldBe("Resolved");
        closed.Owner.ShouldBe("ana");
        closed.History.Select(h => h.Action).ShouldBe(["opened", "assigned", "converged"]);
        (await lab.Trial()).Balanced.ShouldBeTrue();
    }

    [Fact]
    public async Task A_transfer_nobody_asked_for_is_reported_and_a_person_can_close_it_with_a_reason()
    {
        await using var lab = new BankLab();
        var reference = Guid.NewGuid().ToString("N");
        var created = await lab.Bank.PostAsJsonAsync("/transfers", new BankTransferRequest(reference, "uk", "GBP", 42_00, "GB29NWBK60161331926819"));
        created.IsSuccessStatusCode.ShouldBeTrue();

        var found = await Reconcile(lab);

        found.Divergences.ShouldHaveSingleItem().Kind.ShouldBe("UnknownAtLedger");
        var item = (await Items(lab, "Open")).ShouldHaveSingleItem();
        (item.DueAt - item.OpenedAt).ShouldBe(TimeSpan.FromHours(8));

        (await Post(lab, $"/ops/items/{item.Id}/assign", new AssignOpsItemRequest("ana"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Post(lab, $"/ops/items/{item.Id}/resolve", new ResolveOpsItemRequest(" "))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var done = await Post(lab, $"/ops/items/{item.Id}/resolve", new ResolveOpsItemRequest("Test transfer made by the bank, no action needed."));
        done.StatusCode.ShouldBe(HttpStatusCode.OK);
        var resolved = (await done.Content.ReadFromJsonAsync<OpsItemResponse>())!;
        resolved.Status.ShouldBe("Resolved");
        resolved.Overdue.ShouldBeFalse();

        (await Post(lab, $"/ops/items/{item.Id}/resolve", new ResolveOpsItemRequest("again"))).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var summary = (await lab.Ledger.GetFromJsonAsync<OpsSummaryResponse>("/ops/summary"))!;
        summary.ShouldBe(new OpsSummaryResponse(Open: 0, InProgress: 0, Overdue: 0, Resolved: 1, ResolvedInTime: 1));
    }

    [Fact]
    public async Task The_endpoints_refuse_bad_input_and_unknown_items()
    {
        await using var lab = new BankLab();

        (await Post(lab, "/ops/reconciliations", new RunReconciliationRequest("POUNDS"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await lab.Ledger.GetAsync("/ops/items?status=Maybe")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await lab.Ledger.GetAsync($"/ops/items/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Post(lab, $"/ops/items/{Guid.NewGuid()}/assign", new AssignOpsItemRequest("ana"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_bank_that_is_down_answers_503_and_opens_nothing()
    {
        await using var lab = new BankLab(retryAttempts: 1);
        await lab.Chaos(new ChaosSettings { FailBeforeRate = 1.0 });

        var response = await Post(lab, "/ops/reconciliations", new RunReconciliationRequest("GBP"));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await Items(lab)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Taking_and_closing_twice_is_safe_and_leaves_one_entry_each()
    {
        await using var lab = new BankLab();
        await lab.Bank.PostAsJsonAsync("/transfers", new BankTransferRequest(Guid.NewGuid().ToString("N"), "uk", "GBP", 10_00, "GB29NWBK60161331926819"));
        await Reconcile(lab);
        var id = (await Items(lab)).Single().Id;

        (await Post(lab, $"/ops/items/{id}/assign", new AssignOpsItemRequest("ana"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Post(lab, $"/ops/items/{id}/assign", new AssignOpsItemRequest("ana"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Post(lab, $"/ops/items/{id}/resolve", new ResolveOpsItemRequest("Checked with the bank."))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Post(lab, $"/ops/items/{id}/resolve", new ResolveOpsItemRequest("Checked with the bank."))).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Items(lab)).Single().History.Select(h => h.Action).ShouldBe(["opened", "assigned", "resolved"]);
    }

    [Fact]
    public async Task Every_write_needs_an_idempotency_key()
    {
        await using var lab = new BankLab();
        var id = Guid.NewGuid();

        (await lab.Ledger.PostAsJsonAsync("/ops/reconciliations", new RunReconciliationRequest("GBP"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await lab.Ledger.PostAsJsonAsync($"/ops/items/{id}/assign", new AssignOpsItemRequest("ana"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await lab.Ledger.PostAsJsonAsync($"/ops/items/{id}/resolve", new ResolveOpsItemRequest("x"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
