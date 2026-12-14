using System.Text.Json.Nodes;
using Lab.AgentTools;

namespace Lab.AgentTools.Tests;

public class McpServerTests
{
    private static readonly string Customer = "7b1d2c3e-0000-4000-8000-000000000001";

    [Fact]
    public async Task Initialize_announces_the_protocol_and_a_tools_capability()
    {
        var rig = new Rig();

        var reply = await rig.Call("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}", Rig.Agent());

        reply["result"]!["protocolVersion"]!.GetValue<string>().ShouldBe(McpServer.ProtocolVersion);
        reply["result"]!["capabilities"]!["tools"].ShouldNotBeNull();
        reply["result"]!["serverInfo"]!["name"]!.GetValue<string>().ShouldBe("lab-ledger-readonly");
    }

    [Fact]
    public async Task A_notification_gets_no_reply_but_is_still_recorded()
    {
        var rig = new Rig();

        var reply = await rig.Server.HandleAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", Rig.Agent(), default);

        reply.ShouldBeNull();
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Method.ShouldBe("notifications/initialized");
    }

    [Fact]
    public async Task The_tool_list_shows_only_what_the_scopes_allow()
    {
        var rig = new Rig();

        var reply = await rig.Call("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Rig.Agent("uk", AgentScopes.BalanceRead));

        var names = reply["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        names.ShouldBe(["get_wallet_balance"]);
        reply["result"]!["tools"]![0]!["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task Every_tool_declares_a_scope_that_exists_and_none_can_write()
    {
        var tools = LedgerTools.Create(new RecordingLedger());

        tools.ShouldAllBe(t => AgentScopes.All.Contains(t.RequiredScope));
        tools.Select(t => t.Name).ShouldAllBe(n => n.StartsWith("get_", StringComparison.Ordinal) || n.StartsWith("explain_", StringComparison.Ordinal));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_permitted_call_reaches_the_ledger_and_is_audited_with_who_asked_for_what()
    {
        var rig = new Rig();

        var reply = await rig.Call(Rig.ToolCall("get_wallet_balance", $"{{\"customerId\":\"{Customer}\",\"currency\":\"gbp\"}}"), Rig.Agent());

        reply["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        reply["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldContain($"wallet:uk:{Customer}:GBP");
        var entry = (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem();
        (entry.Agent, entry.Tenant, entry.Tool, entry.Outcome).ShouldBe(("agent-7", "uk", "get_wallet_balance", AuditOutcome.Ok));
        entry.Arguments!.ShouldContain(Customer);
    }

    [Fact]
    public async Task A_call_without_the_scope_is_refused_never_reaches_the_ledger_and_is_audited_as_denied()
    {
        var rig = new Rig();

        var reply = await rig.Call(Rig.ToolCall("get_trial_balance", "{}"), Rig.Agent("uk", AgentScopes.BalanceRead));

        reply["result"]!["isError"]!.GetValue<bool>().ShouldBeTrue();
        reply["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldStartWith("forbidden");
        rig.Ledger.Calls.ShouldBeEmpty();
        var entry = (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem();
        (entry.Outcome, entry.Detail).ShouldBe((AuditOutcome.Denied, $"missing scope {AgentScopes.ReconciliationRead}"));
    }

    [Fact]
    public async Task The_tenant_always_comes_from_the_token_whatever_the_arguments_say()
    {
        var rig = new Rig();

        await rig.Call(Rig.ToolCall("get_wallet_balance", $"{{\"customerId\":\"{Customer}\",\"currency\":\"GBP\",\"tenant\":\"us\"}}"), Rig.Agent("uk"));

        rig.Ledger.Calls.ShouldHaveSingleItem().ShouldStartWith("wallet:uk:");
    }

    [Theory]
    [InlineData("{\"customerId\":\"not-a-guid\",\"currency\":\"GBP\"}")]
    [InlineData("{\"currency\":\"GBP\"}")]
    [InlineData("{\"customerId\":\"7b1d2c3e-0000-4000-8000-000000000001\",\"currency\":\"POUNDS\"}")]
    [InlineData("{\"customerId\":\"7b1d2c3e-0000-4000-8000-000000000001\",\"currency\":42}")]
    public async Task Bad_arguments_are_refused_before_the_ledger_is_asked(string arguments)
    {
        var rig = new Rig();

        var reply = await rig.Call(Rig.ToolCall("get_wallet_statement", arguments), Rig.Agent());

        reply["result"]!["isError"]!.GetValue<bool>().ShouldBeTrue();
        reply["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldStartWith("invalid_arguments");
        rig.Ledger.Calls.ShouldBeEmpty();
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Outcome.ShouldBe(AuditOutcome.Error);
    }

    [Fact]
    public async Task An_unknown_tool_is_a_protocol_error_and_is_audited()
    {
        var rig = new Rig();

        var reply = await rig.Call(Rig.ToolCall("transfer_money", "{}"), Rig.Agent());

        reply["error"]!["code"]!.GetValue<int>().ShouldBe(-32602);
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Outcome.ShouldBe(AuditOutcome.Error);
    }

    [Fact]
    public async Task Malformed_json_and_unknown_methods_get_protocol_errors_and_are_audited()
    {
        var rig = new Rig();

        (await rig.Call("{not json", Rig.Agent()))["error"]!["code"]!.GetValue<int>().ShouldBe(-32700);
        (await rig.Call("[1,2]", Rig.Agent()))["error"]!["code"]!.GetValue<int>().ShouldBe(-32600);
        (await rig.Call("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/list\"}", Rig.Agent()))["error"]!["code"]!.GetValue<int>().ShouldBe(-32601);

        (await rig.Audit.ReadAsync(default)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_ledger_failure_is_reported_to_the_agent_without_internals_and_audited()
    {
        var rig = new Rig();
        rig.Ledger.Fail = new LedgerReadException(503);

        var reply = await rig.Call(Rig.ToolCall("get_ops_summary", "{}"), Rig.Agent());

        reply["result"]!["isError"]!.GetValue<bool>().ShouldBeTrue();
        reply["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldBe("ledger_unavailable: the ledger answered 503");
        (await rig.Audit.ReadAsync(default)).ShouldHaveSingleItem().Detail.ShouldBe("ledger answered 503");
    }

    [Fact]
    public async Task Every_request_leaves_exactly_one_entry_and_the_chain_stays_intact()
    {
        var rig = new Rig();
        var requests = new[]
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            Rig.ToolCall("get_trial_balance", "{}", 3),
            Rig.ToolCall("get_ops_summary", "{}", 4),
            Rig.ToolCall("nope", "{}", 5),
            "garbage",
        };

        foreach (var request in requests)
        {
            await rig.Server.HandleAsync(request, Rig.Agent(), default);
        }

        (await rig.Audit.ReadAsync(default)).Count.ShouldBe(requests.Length);
        (await rig.Audit.VerifyAsync(default)).ShouldBeTrue();
    }
}
