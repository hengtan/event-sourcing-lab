using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.TestSupport;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;
using Lab.Transfers.Host;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Transfers.IntegrationTests;

/// <summary>
/// The proof for a transfer that stops with money in the middle. Accounts refuses every credit, so neither the destination nor the refund lands:
/// the saga parks, the attention item shows the exact amount, the money in transit report shows it too, and once Accounts is back a person
/// releases the transfer, which finishes exactly once while the item closes and the report returns to zero. The other shape is a credit whose
/// answer never comes back: the saga parks on it without refunding, a forced compensation is refused because it could pay out twice, and a
/// resume asks again with the same reference.
/// </summary>
public class TransferAttentionTests
{
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private static readonly Dictionary<string, string?> FastSweep = new() { ["Transfers:Attention:SweepMillis"] = "100" };

    private enum Fault { Refused, NoAnswer, LandsWithNoAnswer }

    /// <summary>
    /// Every credit, the refund included, fails while <see cref="Down"/> is set: Accounts refuses it, never answers, or applies it and the answer
    /// is lost on the way back. With <c>debitsToo</c> the debit also lands with its answer lost.
    /// </summary>
    private sealed class CreditOutage(IAccountsGateway inner, Fault fault, bool debitsToo = false) : IAccountsGateway
    {
        public volatile bool Down = true;

        public async Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct)
        {
            if (!Down || !debitsToo)
            {
                return await inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);
            }

            await inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);
            throw new HttpRequestException("Accounts did not answer in time.");
        }

        public async Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null)
        {
            if (!Down)
            {
                return await inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
            }

            if (fault == Fault.Refused)
            {
                return Error.BusinessRule("account.frozen", "The account is frozen.");
            }

            if (fault == Fault.LandsWithNoAnswer)
            {
                await inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
            }

            throw new HttpRequestException("Accounts did not answer in time.");
        }
    }

    private static string Token(string subject, string role, string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static Dictionary<string, string?> Secured() => new(FastSweep) { ["Auth:SigningKey"] = Settings.SigningKey };

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url, object? body = null, string? key = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<T>())!;

    private static async Task<string?> ProblemTitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("title").GetString();

    private static Task<TransferAttentionResponse> ItemAsync(TransferHarness harness, Guid id, Func<TransferAttentionResponse, bool> until, string? token = null) =>
        Eventually.AsyncValue(async () =>
        {
            var response = await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/attention/{id}", token: token);
            return response.StatusCode == HttpStatusCode.OK && await ReadAsync<TransferAttentionResponse>(response) is { } item && until(item) ? item : null;
        }, TimeSpan.FromSeconds(30));

    private static async Task<MoneyInTransitResponse> InTransitAsync(TransferHarness harness, string? token = null) =>
        await ReadAsync<MoneyInTransitResponse>(await SendAsync(harness.Transfers, HttpMethod.Get, "/ops/transfers/in-transit", token: token));

    private static Task<TransferWatch> WatchAsync(TransferHarness harness) =>
        harness.TransferServices.GetRequiredService<TransferAttentionMonitor>().SweepAsync(default);

    [RequiresInfraFact(5432)]
    public async Task A_transfer_whose_credits_are_refused_for_good_parks_with_its_exact_amount_and_a_resume_finishes_it_exactly_once()
    {
        await using var harness = new TransferHarness();
        CreditOutage? outage = null;
        await harness.StartTransfersAsync(real => outage = new CreditOutage(real, Fault.Refused), FastSweep);
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 123.45m);
        var parked = await ItemAsync(harness, id, _ => true);
        var transit = await InTransitAsync(harness);
        var whileParked = await WatchAsync(harness);
        var debited = (await harness.LedgerAsync(from)).Balance;

        parked.Step.ShouldBe("debit-source");
        parked.Compensating.ShouldBeTrue();
        parked.MoneyAtRisk.ShouldBeTrue();
        parked.AmountAtRiskMinor.ShouldBe(12_345);
        parked.Currency.ShouldBe("BRL");
        parked.Status.ShouldBe("Open");
        parked.Owner.ShouldBeNull();
        parked.TransferStatus.ShouldBe("NeedsAttention");
        parked.DueAt.ShouldBe(parked.OpenedAt.AddHours(4));
        transit.Transfers.ShouldBe(1);
        transit.Totals.ShouldBe([new MoneyInTransitTotalResponse("BRL", 12_345, 1)]);
        transit.Lines.Single().TransferId.ShouldBe(id);
        transit.Lines.Single().Parked.ShouldBeTrue();
        whileParked.Parked.ShouldBe(1);
        whileParked.Unsettled.ShouldBe(1);
        whileParked.OldestUnsettledAgeSeconds.ShouldBeGreaterThan(0);
        debited.ShouldBe(876.55m);

        outage!.Down = false;
        var key = Guid.NewGuid().ToString();
        var resumed = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Accounts is back."), key);
        var accepted = await ReadAsync<TransferStaffActionResponse>(resumed);
        var closed = await ItemAsync(harness, id, i => i.Status == "Resolved");
        var replay = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Accounts is back."), key);
        var second = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Once more."), Guid.NewGuid().ToString());
        var actions = await ReadAsync<List<TransferStaffActionRecordResponse>>(await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/{id}/actions"));

        resumed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        accepted.Action.ShouldBe("resumed");
        accepted.TransferStatus.ShouldBe("Compensating");
        accepted.Item.Status.ShouldBe("InProgress");
        (await harness.TransferAsync(id))!.Status.ShouldBe("Compensated");
        closed.Resolution.ShouldBe("The transfer finished as Compensated.");
        closed.History.Select(h => h.Action).ShouldBe(["opened", "resumed", "closed"]);
        (await InTransitAsync(harness)).Transfers.ShouldBe(0);
        (await InTransitAsync(harness)).Totals.ShouldBeEmpty();
        (await WatchAsync(harness)).ShouldBe(new TransferWatch(0, 0, 0));
        replay.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        replay.Headers.GetValues(IdempotencyScope.ReplayedHeader).Single().ShouldBe("true");
        (await ReadAsync<TransferStaffActionResponse>(replay)).ShouldBeEquivalentTo(accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemTitleAsync(second)).ShouldBe("saga.not_parked");
        actions.Select(a => (a.Action, a.Status, a.ErrorCode)).ShouldBe([("resumed", 202, null), ("resumed", 409, "saga.not_parked")]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(1_000m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(0m);
        (await harness.TransferAsync(id))!.History.Count(h => h == "debit-source:compensated").ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task A_credit_that_landed_but_never_answered_parks_without_a_refund_and_a_resume_completes_it_without_crediting_twice()
    {
        await using var harness = new TransferHarness();
        CreditOutage? outage = null;
        await harness.StartTransfersAsync(real => outage = new CreditOutage(real, Fault.LandsWithNoAnswer), FastSweep);
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 300m);
        var parked = await ItemAsync(harness, id, _ => true);
        var balances = ((await harness.LedgerAsync(from)).Balance, (await harness.LedgerAsync(to)).Balance);
        var tooEarly = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Too early."), Guid.NewGuid().ToString());
        var parkedAgain = await ItemAsync(harness, id, i => i.History.Any(h => h.Action == "parked_again"));
        outage!.Down = false;
        var resumed = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Accounts answers again."), Guid.NewGuid().ToString());
        var closed = await ItemAsync(harness, id, i => i.Status == "Resolved");

        parked.Step.ShouldBe("credit-destination");
        parked.Compensating.ShouldBeFalse();
        parked.MoneyAtRisk.ShouldBeTrue();
        parked.AmountAtRiskMinor.ShouldBe(30_000);
        balances.ShouldBe((700m, 300m));
        tooEarly.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        parkedAgain.Status.ShouldBe("InProgress");
        parkedAgain.TransferStatus.ShouldBe("NeedsAttention");
        resumed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        closed.Resolution.ShouldBe("The transfer finished as Completed.");
        closed.History.Select(h => h.Action).ShouldBe(["opened", "resumed", "parked_again", "resumed", "closed"]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(700m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(300m);
        (await harness.TransferAsync(id))!.History.ShouldBe(
            ["debit-source:done", "credit-destination:outcome_unknown", "resumed", "credit-destination:outcome_unknown", "resumed", "credit-destination:done", "notify-participants:done", "completed"]);
    }

    [RequiresInfraFact(5432)]
    public async Task A_debit_that_landed_but_never_answered_counts_as_money_in_transit_and_a_resume_completes_the_transfer_once()
    {
        await using var harness = new TransferHarness();
        CreditOutage? outage = null;
        await harness.StartTransfersAsync(real => outage = new CreditOutage(real, Fault.NoAnswer, debitsToo: true), FastSweep);
        var from = await harness.OpenAccountAsync(200m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 50m);
        var parked = await ItemAsync(harness, id, _ => true);
        var transit = await InTransitAsync(harness);
        outage!.Down = false;
        await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Accounts answers again."), Guid.NewGuid().ToString());
        var closed = await ItemAsync(harness, id, i => i.Status == "Resolved");

        parked.Step.ShouldBe("debit-source");
        parked.Compensating.ShouldBeFalse();
        parked.MoneyAtRisk.ShouldBeTrue();
        parked.AmountAtRiskMinor.ShouldBe(5_000);
        transit.Totals.ShouldBe([new MoneyInTransitTotalResponse("BRL", 5_000, 1)]);
        closed.Resolution.ShouldBe("The transfer finished as Completed.");
        (await harness.LedgerAsync(from)).Balance.ShouldBe(150m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(50m);
        (await InTransitAsync(harness)).Transfers.ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task A_forced_compensation_is_refused_while_a_credit_outcome_is_unknown_and_a_resume_settles_it_without_paying_twice()
    {
        await using var harness = new TransferHarness();
        CreditOutage? outage = null;
        await harness.StartTransfersAsync(real => outage = new CreditOutage(real, Fault.LandsWithNoAnswer), FastSweep);
        var from = await harness.OpenAccountAsync(500m);
        var to = await harness.OpenAccountAsync(0m);
        var id = await harness.StartTransferAsync(from, to, 40m);
        await ItemAsync(harness, id, _ => true);
        outage!.Down = false;
        var key = Guid.NewGuid().ToString();

        var missingReason = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/compensate", new TransferStaffActionRequest(" "), key);
        var forced = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/compensate", new TransferStaffActionRequest("The destination shows no credit."), key);
        var forcedAgain = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/compensate", new TransferStaffActionRequest("The destination shows no credit."), key);
        var stillParked = (await harness.TransferAsync(id))!.Status;
        var transit = await InTransitAsync(harness);
        var watch = await WatchAsync(harness);
        var balancesAfterRefusal = ((await harness.LedgerAsync(from)).Balance, (await harness.LedgerAsync(to)).Balance);
        var reused = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("The destination shows no credit."), key);
        var resumed = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Accounts answers again."), Guid.NewGuid().ToString());
        var closed = await ItemAsync(harness, id, i => i.Status == "Resolved");
        var actions = await ReadAsync<List<TransferStaffActionRecordResponse>>(await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/{id}/actions"));
        var unknown = await SendAsync(
            harness.Transfers, HttpMethod.Post, $"/ops/transfers/{Guid.NewGuid()}/resume", new TransferStaffActionRequest("No such transfer."), Guid.NewGuid().ToString());

        missingReason.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        forced.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemTitleAsync(forced)).ShouldBe("saga.outcome_unknown");
        forcedAgain.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        forcedAgain.Headers.GetValues(IdempotencyScope.ReplayedHeader).Single().ShouldBe("true");
        stillParked.ShouldBe("NeedsAttention");
        transit.Totals.ShouldBe([new MoneyInTransitTotalResponse("BRL", 4_000, 1)]);
        watch.Parked.ShouldBe(1);
        watch.Unsettled.ShouldBe(1);
        balancesAfterRefusal.ShouldBe((460m, 40m));
        reused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitleAsync(reused)).ShouldBe("idempotency.key_reuse");
        resumed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        closed.Resolution.ShouldBe("The transfer finished as Completed.");
        actions.Select(a => (a.Action, a.Status, a.ErrorCode)).ShouldBe([("compensation_forced", 409, "saga.outcome_unknown"), ("resumed", 202, null)]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(460m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(40m);
        (await harness.TransferAsync(id))!.History.ShouldNotContain("compensation_forced");
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [RequiresInfraFact(5432)]
    public async Task Forcing_the_compensation_of_a_parked_refund_goes_on_from_its_cursor_and_refunds_once()
    {
        await using var harness = new TransferHarness();
        CreditOutage? outage = null;
        await harness.StartTransfersAsync(real => outage = new CreditOutage(real, Fault.Refused), FastSweep);
        var from = await harness.OpenAccountAsync(500m);
        var to = await harness.OpenAccountAsync(0m);
        var id = await harness.StartTransferAsync(from, to, 40m);
        var parked = await ItemAsync(harness, id, _ => true);
        outage!.Down = false;

        var compensated = await SendAsync(
            harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/compensate", new TransferStaffActionRequest("Refund the source."), Guid.NewGuid().ToString());
        var closed = await ItemAsync(harness, id, i => i.Status == "Resolved");

        parked.Compensating.ShouldBeTrue();
        compensated.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ReadAsync<TransferStaffActionResponse>(compensated)).Action.ShouldBe("compensation_forced");
        closed.Resolution.ShouldBe("The transfer finished as Compensated.");
        (await harness.LedgerAsync(from)).Balance.ShouldBe(500m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(0m);
        (await harness.TransferAsync(id))!.History.Count(h => h == "debit-source:compensated").ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task An_assignment_is_recorded_and_a_retry_of_an_old_one_replays_its_answer_without_taking_the_item_back()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new CreditOutage(real, Fault.Refused), FastSweep);
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);
        var id = await harness.StartTransferAsync(from, to, 10m);
        await ItemAsync(harness, id, _ => true);
        var first = Guid.NewGuid().ToString();
        var url = $"/ops/transfers/attention/{id}/assign";

        var toBruno = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest("bruno"), first);
        var toCarla = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest("carla"), Guid.NewGuid().ToString());
        var retried = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest("bruno"), first);
        var reused = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest("dave"), first);
        var blank = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest(" "), Guid.NewGuid().ToString());
        var tooLong = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest(new string('x', TransferOps.MaxOwnerLength + 1)), Guid.NewGuid().ToString());
        var noKey = await SendAsync(harness.Transfers, HttpMethod.Post, url, new AssignTransferAttentionRequest("erin"));
        var missing = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/attention/{Guid.NewGuid()}/assign", new AssignTransferAttentionRequest("erin"), Guid.NewGuid().ToString());
        var item = await ReadAsync<TransferAttentionResponse>(await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/attention/{id}"));
        var actions = await ReadAsync<List<TransferStaffActionRecordResponse>>(await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/{id}/actions"));

        toBruno.StatusCode.ShouldBe(HttpStatusCode.OK);
        toBruno.Headers.Contains(IdempotencyScope.ReplayedHeader).ShouldBeFalse();
        toCarla.StatusCode.ShouldBe(HttpStatusCode.OK);
        retried.StatusCode.ShouldBe(HttpStatusCode.OK);
        retried.Headers.GetValues(IdempotencyScope.ReplayedHeader).Single().ShouldBe("true");
        (await ReadAsync<TransferAttentionResponse>(retried)).ShouldBeEquivalentTo(await ReadAsync<TransferAttentionResponse>(toBruno));
        reused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitleAsync(reused)).ShouldBe("idempotency.key_reuse");
        blank.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemTitleAsync(blank)).ShouldBe("ops.owner_required");
        tooLong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        noKey.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ProblemTitleAsync(missing)).ShouldBe("ops.not_found");
        item.Owner.ShouldBe("carla");
        item.History.Where(h => h.Action == "assigned").Select(h => h.Note).ShouldBe(["bruno", "carla"]);
        actions.Select(a => (a.Action, a.Reason, a.Status)).ShouldBe([("assigned", "bruno", 200), ("assigned", "carla", 200)]);
    }

    [RequiresInfraFact(5432)]
    public async Task Only_staff_of_the_transfer_tenant_see_or_release_it_and_the_audit_trail_names_who_acted()
    {
        await using var harness = new TransferHarness();
        CreditOutage? outage = null;
        await harness.StartTransfersAsync(real => outage = new CreditOutage(real, Fault.Refused), Secured());
        var from = await harness.OpenAccountAsync(300m);
        var to = await harness.OpenAccountAsync(0m);
        var started = await SendAsync(
            harness.Transfers, HttpMethod.Post, "/transfers", new StartTransferRequest(from, to, 25m), Guid.NewGuid().ToString(), Token("payroll", LabRoles.Service, "acme"));
        var id = (await ReadAsync<TransferResponse>(started)).TransferId;
        var ana = Token("ana", LabRoles.Operator, "acme");
        var other = Token("otto", LabRoles.Operator, "globex");
        await ItemAsync(harness, id, _ => true, ana);
        outage!.Down = false;

        var customer = await SendAsync(harness.Transfers, HttpMethod.Get, "/ops/transfers/in-transit", token: Token("alice", LabRoles.Customer, "acme"));
        var service = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Try."), Guid.NewGuid().ToString(), Token("payroll", LabRoles.Service, "acme"));
        var foreignRead = await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/attention/{id}", token: other);
        var foreignTransit = await InTransitAsync(harness, other);
        var foreignResume = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Not mine."), Guid.NewGuid().ToString(), other);
        var stillParked = (await ReadAsync<TransferResponse>(
            await SendAsync(harness.Transfers, HttpMethod.Get, $"/transfers/{id}", token: Token("payroll", LabRoles.Service, "acme")))).Status;
        var ownTransit = await InTransitAsync(harness, ana);
        var assigned = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/attention/{id}/assign", new AssignTransferAttentionRequest("bruno"), Guid.NewGuid().ToString(), ana);
        var resumed = await SendAsync(harness.Transfers, HttpMethod.Post, $"/ops/transfers/{id}/resume", new TransferStaffActionRequest("Accounts is back."), Guid.NewGuid().ToString(), ana);
        var closed = await ItemAsync(harness, id, i => i.Status == "Resolved", ana);
        var trail = await ReadAsync<List<TransferStaffActionRecordResponse>>(await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/{id}/actions", token: ana));
        var foreignTrail = await ReadAsync<List<TransferStaffActionRecordResponse>>(await SendAsync(harness.Transfers, HttpMethod.Get, $"/ops/transfers/{id}/actions", token: other));

        customer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        service.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        foreignRead.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        foreignTransit.Transfers.ShouldBe(0);
        foreignResume.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        stillParked.ShouldBe("NeedsAttention");
        ownTransit.Totals.ShouldBe([new MoneyInTransitTotalResponse("BRL", 2_500, 1)]);
        (await ReadAsync<TransferAttentionResponse>(assigned)).Owner.ShouldBe("bruno");
        resumed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ReadAsync<TransferStaffActionResponse>(resumed)).Actor.ShouldBe("ana");
        closed.Owner.ShouldBe("bruno");
        closed.History.Select(h => (h.Actor, h.Action)).ShouldBe([("system", "opened"), ("ana", "assigned"), ("ana", "resumed"), ("system", "closed")]);
        trail.Select(a => (a.Actor, a.Action, a.Status, a.Reason)).ShouldBe([("ana", "assigned", 200, "bruno"), ("ana", "resumed", 202, "Accounts is back.")]);
        foreignTrail.Select(a => (a.Actor, a.Status, a.ErrorCode)).ShouldBe([("otto", 404, "transfer.not_found")]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(300m);
    }

    [RequiresInfraFact(5432)]
    public async Task A_transfer_from_an_account_that_does_not_exist_is_refused_before_anything_starts()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var to = await harness.OpenAccountAsync(0m);

        var refused = await harness.PostTransferAsync(Guid.NewGuid(), to, 10m, Guid.NewGuid());

        refused.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ProblemTitleAsync(refused)).ShouldBe("account.not_found");
        (await harness.CountAsync("sagas")).ShouldBe(0);
    }
}
