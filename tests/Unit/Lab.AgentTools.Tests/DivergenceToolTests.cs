using System.Text.Json;
using System.Text.Json.Nodes;
using Lab.AgentTools;

namespace Lab.AgentTools.Tests;

public class DivergenceToolTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Opened = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid PayoutId = Guid.Parse("4f1c2b3a-0000-4000-8000-00000000aa01");
    private static readonly Guid CustomerId = Guid.Parse("7b1d2c3e-0000-4000-8000-00000000c0de");
    private const string Destination = "GB29NWBK60161331926819";
    private const string TransferId = "tr_live_998877";
    private static readonly string Reference = PayoutId.ToString("N");
    private static readonly Guid ItemId = Guid.Parse("11111111-0000-4000-8000-000000000001");

    private static EvidencePayout Payout(string? status, params EvidencePayoutEvent[] events) =>
        new(PayoutId, CustomerId, "GBP", 150_00, Destination, status, TransferId, null, events.Count(e => e.Applied), events.LastOrDefault(e => e.Applied)?.Revision, events.Length, events);

    private static DivergenceEvidence Evidence(
        string kind, EvidencePayout? payout = null, long? bookSettled = null, EvidenceBankLine? bank = null, string tenant = "uk", string statement = "read",
        IReadOnlyList<EvidenceJournal>? journals = null, IReadOnlyList<EvidenceJournal>? nearby = null) =>
        new(tenant, kind, Reference, "GBP", Opened, null, Opened.AddHours(-24), Opened.AddHours(24),
            new EvidenceItem(ItemId, kind, Reference, "Open", Opened), payout, journals ?? [], bookSettled, bookSettled ?? 0, bookSettled is null ? 0 : 1,
            nearby ?? [], false, statement, bank);

    private static EvidenceBankLine Line(long amount) => new(Reference, TransferId, amount, "GBP", Opened.AddHours(-1));

    private static (Rig Rig, string Body) With(DivergenceEvidence evidence, string arguments = "")
    {
        var rig = new Rig();
        rig.Ledger.Evidence = JsonSerializer.Serialize(evidence, Web);
        return (rig, Rig.ToolCall(DivergenceTool.Name, arguments.Length == 0 ? $"{{\"itemId\":\"{ItemId}\"}}" : arguments));
    }

    private static JsonNode Output(JsonNode reply)
    {
        reply["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse(reply.ToJsonString());
        return JsonNode.Parse(reply["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
    }

    private static string Text(JsonNode reply) => reply["result"]!["content"]![0]!["text"]!.GetValue<string>();

    [Fact]
    public async Task A_fee_the_bank_took_from_a_payout_is_explained_as_a_fee_with_the_difference()
    {
        var settle = new EvidenceJournal($"payout:{PayoutId}:settle", Opened.AddHours(-2), 150_00, false);
        var (rig, body) = With(Evidence("AmountMismatch", Payout("Settled", new EvidencePayoutEvent(0, "payout.requested", Opened.AddHours(-3), true)), 150_00, Line(149_25), journals: [settle]));

        var output = Output(await rig.Call(body, Rig.Agent()));

        output["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("fee_deducted_by_bank");
        output["explanation"]!["differenceMinor"]!.GetValue<long>().ShouldBe(-75);
        output["explanation"]!["summary"]!.GetValue<string>().ShouldContain("75 GBP minor units less");
        output["explanation"]!["basis"]!.GetValue<string>().ShouldContain("not a verified cause");
        output["ledgerEntry"]!["found"]!.GetValue<bool>().ShouldBeTrue();
        output["bankLine"]!["amountMinor"]!.GetValue<long>().ShouldBe(149_25);
        output["balanceAsOf"]!["amountMinor"]!.GetValue<long>().ShouldBe(150_00);
    }

    [Fact]
    public async Task A_payout_the_bank_reports_and_the_ledger_does_not_have_is_explained_as_unknown_to_the_ledger()
    {
        var (rig, body) = With(Evidence("UnknownAtLedger", bank: Line(77_00)));

        var output = Output(await rig.Call(body, Rig.Agent()));

        output["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("transfer_unknown_to_ledger");
        output["payoutAsOf"].ShouldBeNull();
        output["ledgerEntry"]!["found"]!.GetValue<bool>().ShouldBeFalse();
        output["bankLine"]!["found"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task A_settlement_the_ledger_never_applied_names_the_status_as_of_the_instant_and_what_happened_after()
    {
        var payout = Payout(
            "Submitted",
            new(0, "payout.requested", Opened.AddHours(-3), true),
            new(1, "payout.submitted", Opened.AddHours(-3), true),
            new(2, "payout.settled", Opened.AddHours(5), false));
        var (rig, body) = With(Evidence("StatusMismatch", payout, bank: Line(150_00)));

        var output = Output(await rig.Call(body, Rig.Agent()));

        output["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("settlement_not_applied");
        output["explanation"]!["summary"]!.GetValue<string>().ShouldContain("still Submitted");
        output["explanation"]!["summary"]!.GetValue<string>().ShouldContain("payout.settled at revision 2");
        output["payoutAsOf"]!["status"]!.GetValue<string>().ShouldBe("Submitted");
        output["payoutAsOf"]!["lastRevisionApplied"]!.GetValue<long>().ShouldBe(1);
    }

    [Fact]
    public async Task A_settlement_after_the_payout_failed_warns_that_money_may_have_left_twice()
    {
        var payout = Payout("Failed", new(0, "payout.requested", Opened.AddHours(-3), true), new(1, "payout.failed", Opened.AddHours(-2), true)) with { FailureReason = "bank.destination_closed" };
        var (rig, body) = With(Evidence("StatusMismatch", payout, bank: Line(150_00)));

        Output(await rig.Call(body, Rig.Agent()))["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("settled_after_failure");
    }

    [Fact]
    public async Task A_bank_that_could_not_be_read_is_reported_instead_of_a_guess()
    {
        var (rig, body) = With(Evidence("MissingAtBank", Payout("Settled"), 150_00, statement: "unavailable"));

        Output(await rig.Call(body, Rig.Agent()))["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("bank_statement_unavailable");
    }

    [Fact]
    public async Task The_customer_the_destination_and_the_transfer_id_never_leave_the_tool_whole()
    {
        var (rig, body) = With(Evidence("StatusMismatch", Payout("Submitted", new EvidencePayoutEvent(0, "payout.requested", Opened, true)), bank: Line(150_00)));

        var reply = await rig.Call(body, Rig.Agent());
        var text = Text(reply);

        text.ShouldNotContain(CustomerId.ToString("N"));
        text.ShouldNotContain(CustomerId.ToString());
        text.ShouldNotContain(Destination);
        text.ShouldNotContain(TransferId);
        var output = Output(reply);
        output["payoutAsOf"]!["customer"]!.GetValue<string>().ShouldBe("****c0de");
        output["payoutAsOf"]!["destination"]!.GetValue<string>().ShouldBe("GB****19");
        output["bankLine"]!["transferId"]!.GetValue<string>().ShouldBe("****8877");
    }

    [Fact]
    public async Task The_tenant_comes_from_the_token_and_asking_for_another_one_is_denied_before_the_ledger()
    {
        var (rig, _) = With(Evidence("None"));

        var reply = await rig.Call(Rig.ToolCall(DivergenceTool.Name, $"{{\"itemId\":\"{ItemId}\",\"tenant\":\"uk\"}}"), Rig.Agent("us"));

        Text(reply).ShouldStartWith("forbidden");
        rig.Ledger.Calls.ShouldBeEmpty();
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Outcome.ShouldBe(AuditOutcome.Denied);
    }

    [Fact]
    public async Task An_answer_the_ledger_gives_for_another_tenant_is_discarded()
    {
        var (rig, body) = With(Evidence("UnknownAtLedger", bank: Line(77_00), tenant: "uk"));

        var reply = await rig.Call(body, Rig.Agent("us"));

        Text(reply).ShouldStartWith("forbidden");
        Text(reply).ShouldNotContain("77");
        rig.Ledger.Calls.ShouldBe(["divergence:us"]);
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Outcome.ShouldBe(AuditOutcome.Denied);
    }

    [Theory]
    [InlineData("{\"itemId\":\"11111111-0000-4000-8000-000000000001\",\"maxEvents\":51}")]
    [InlineData("{\"itemId\":\"11111111-0000-4000-8000-000000000001\",\"maxEvents\":0}")]
    [InlineData("{\"itemId\":\"11111111-0000-4000-8000-000000000001\",\"windowHours\":73}")]
    [InlineData("{\"itemId\":\"11111111-0000-4000-8000-000000000001\",\"revision\":-1}")]
    [InlineData("{\"itemId\":\"11111111-0000-4000-8000-000000000001\",\"limit\":5}")]
    [InlineData("{\"itemId\":\"nope\"}")]
    [InlineData("{\"currency\":\"GBP\",\"reference\":\"abc\"}")]
    [InlineData("{\"itemId\":\"11111111-0000-4000-8000-000000000001\",\"currency\":\"GBP\",\"reference\":\"abc\"}")]
    [InlineData("{\"currency\":\"GBP\",\"reference\":\"a b\",\"asOf\":\"2026-03-02T09:00:00Z\"}")]
    [InlineData("{\"currency\":\"GBP\",\"reference\":\"abc\",\"asOf\":\"yesterday\"}")]
    public async Task Out_of_bounds_or_malformed_arguments_are_refused_before_the_ledger_is_asked(string arguments)
    {
        var (rig, _) = With(Evidence("None"));

        var reply = await rig.Call(Rig.ToolCall(DivergenceTool.Name, arguments), Rig.Agent());

        Text(reply).ShouldStartWith("invalid_arguments");
        rig.Ledger.Calls.ShouldBeEmpty();
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Outcome.ShouldBe(AuditOutcome.Error);
    }

    [Fact]
    public async Task The_bounds_are_passed_to_the_ledger_and_enforced_again_on_what_comes_back()
    {
        var events = Enumerable.Range(0, 30).Select(i => new EvidencePayoutEvent(i, "payout.submitted", Opened.AddMinutes(i), true)).ToArray();
        var nearby = Enumerable.Range(0, 30).Select(i => new EvidenceJournal($"j{i}", Opened.AddMinutes(i), 1, false)).ToList();
        var (rig, _) = With(Evidence("StatusMismatch", Payout("Submitted", events), bank: Line(1), nearby: nearby));

        var output = Output(await rig.Call(Rig.ToolCall(DivergenceTool.Name, $"{{\"itemId\":\"{ItemId}\",\"maxEvents\":5,\"windowHours\":2}}"), Rig.Agent()));

        rig.Ledger.LastDivergence.ShouldBe(new DivergenceRequest(ItemId, null, null, null, null, 5, 2));
        output["events"]!.AsArray().Count.ShouldBe(5);
        output["clearingJournalsNearby"]!.AsArray().Count.ShouldBe(5);
        output["truncated"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task Without_bounds_the_defaults_apply_and_the_time_travel_arguments_reach_the_ledger()
    {
        var (rig, _) = With(Evidence("None"));

        await rig.Call(Rig.ToolCall(DivergenceTool.Name, "{\"currency\":\"gbp\",\"reference\":\"abc\",\"asOf\":\"2026-03-02T08:00:00Z\",\"revision\":3}"), Rig.Agent());

        rig.Ledger.LastDivergence.ShouldBe(new DivergenceRequest(
            null, "GBP", "abc", new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero), 3, DivergenceBounds.DefaultEvents, DivergenceBounds.DefaultWindowHours));
    }

    [Fact]
    public async Task A_call_is_audited_with_the_agent_the_tenant_the_tool_and_the_arguments_and_not_the_answer()
    {
        var (rig, body) = With(Evidence("UnknownAtLedger", bank: Line(77_00)));

        await rig.Call(body, Rig.Agent());

        var entry = (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem();
        (entry.Agent, entry.Tenant, entry.Method, entry.Tool, entry.Outcome).ShouldBe(("agent-7", "uk", "tools/call", DivergenceTool.Name, AuditOutcome.Ok));
        entry.Arguments!.ShouldContain(ItemId.ToString());
        entry.Detail!.ShouldEndWith("chars");
        entry.Detail.ShouldNotContain("7700");
        (await rig.Audit.VerifyAsync(default)).ShouldBeTrue();
    }

    [Fact]
    public async Task Without_the_reconciliation_scope_the_tool_is_not_listed_and_a_call_is_denied()
    {
        var (rig, body) = With(Evidence("None"));

        var list = await rig.Call("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Rig.Agent("uk", AgentScopes.BalanceRead, AgentScopes.StatementRead));
        var reply = await rig.Call(body, Rig.Agent("uk", AgentScopes.BalanceRead));

        list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ShouldNotContain(DivergenceTool.Name);
        Text(reply).ShouldStartWith("forbidden");
        rig.Ledger.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_item_the_ledger_does_not_have_for_this_tenant_is_not_found()
    {
        var (rig, body) = With(Evidence("None"));
        rig.Ledger.Fail = new LedgerReadException(404);

        Text(await rig.Call(body, Rig.Agent())).ShouldStartWith("not_found");
    }

    [Fact]
    public async Task A_part_the_ledger_marks_as_not_found_is_read_as_absent()
    {
        var rig = new Rig();
        rig.Ledger.Evidence = """
            {"tenantId":"uk","kind":"UnknownAtLedger","reference":"abc","currency":"GBP","asOf":"2026-03-02T09:00:00Z","windowFrom":"2026-03-01T09:00:00Z",
             "windowTo":"2026-03-03T09:00:00Z","maxEvents":20,"item":{"found":false,"id":null},"payout":{"found":false,"id":null,"customerId":null,"eventsApplied":0,"eventsTotal":0,"events":[]},
             "payoutJournals":[],"bookSettledMinor":null,"clearingBalanceAsOfMinor":-500,"clearingJournalsApplied":1,"clearingJournalsNearby":[],"truncated":false,
             "bankStatement":"read","bankLine":{"found":true,"reference":"abc","transferId":"tr_123456","amountMinor":1234,"currency":"GBP","bookedAt":"2026-03-02T08:00:00Z"}}
            """;

        var output = Output(await rig.Call(Rig.ToolCall(DivergenceTool.Name, "{\"currency\":\"GBP\",\"reference\":\"abc\",\"asOf\":\"2026-03-02T09:00:00Z\"}"), Rig.Agent()));

        output["payoutAsOf"].ShouldBeNull();
        output["target"]!["itemId"].ShouldBeNull();
        output["bankLine"]!["amountMinor"]!.GetValue<long>().ShouldBe(1234);
        output["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("transfer_unknown_to_ledger");
    }

    [Fact]
    public async Task The_tool_is_announced_as_read_only()
    {
        var rig = new Rig();

        var list = await rig.Call("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Rig.Agent());

        var tool = list["result"]!["tools"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == DivergenceTool.Name)!;
        tool["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeTrue();
        tool["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeFalse();
    }
}
