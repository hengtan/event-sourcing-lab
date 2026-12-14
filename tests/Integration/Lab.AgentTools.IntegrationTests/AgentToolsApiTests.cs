extern alias ledger;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Lab.AgentTools.Api;
using Lab.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.AgentTools.IntegrationTests;

public sealed class AgentToolsApiTests : IAsyncLifetime
{
    private static readonly AuthSettings Settings = new(new string('k', 48));
    private static readonly TokenIssuer Issuer = new(Settings, TimeProvider.System);

    private readonly WebApplicationFactory<ledger::Program> _ledger = new WebApplicationFactory<ledger::Program>()
        .WithWebHostBuilder(b => b.UseSetting("Auth:SigningKey", Settings.SigningKey));

    private readonly List<string> _methodsSeenByLedger = [];
    private WebApplicationFactory<Program> _tools = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _ = _ledger.Server;
        _tools = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey);
            b.ConfigureServices(services => services.AddHttpClient<ILedgerReader, HttpLedgerReader>()
                .ConfigurePrimaryHttpMessageHandler(() => new Spy(_ledger.Server.CreateHandler(), _methodsSeenByLedger)));
        });
        _client = _tools.CreateClient();
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _tools.DisposeAsync();
        await _ledger.DisposeAsync();
    }

    private sealed class Spy(HttpMessageHandler inner, List<string> methods) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            methods.Add(request.Method.Method);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static string Operator(string tenant = "uk") => Issuer.Issue("ops-1", LabRoles.Operator, TimeSpan.FromMinutes(5), tenant).Value;

    private async Task FundAsync(Guid customer, long amount, string tenant = "uk")
    {
        using var http = _ledger.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/wallets/fund") { Content = JsonContent.Create(new { customerId = customer, currency = "GBP", amountMinor = amount }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Issuer.Issue("bank", LabRoles.Service, TimeSpan.FromMinutes(5), tenant).Value);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        (await http.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    private async Task<string> MintAsync(string tenant, string[] scopes, int ttl = 10, string? agent = "agent-7", string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/agent-tokens") { Content = JsonContent.Create(new { agentId = agent, tenant, scopes, ttlMinutes = ttl }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? Operator(tenant));
        var response = await _client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["token"]!.GetValue<string>();
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> McpAsync(string? token, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private static string Call(string tool, string arguments) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{{\"name\":\"{tool}\",\"arguments\":{arguments}}}}}";

    private async Task<JsonNode> AuditAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/agent-audit");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Operator());
        return JsonNode.Parse(await (await _client.SendAsync(request)).Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task An_agent_with_the_scope_reads_a_real_balance_through_the_real_ledger_and_the_call_is_audited()
    {
        var customer = Guid.NewGuid();
        await FundAsync(customer, 12_345);
        var token = await MintAsync("uk", [AgentScopes.BalanceRead]);

        var (status, body) = await McpAsync(token, Call("get_wallet_balance", $"{{\"customerId\":\"{customer}\",\"currency\":\"GBP\"}}"));

        status.ShouldBe(HttpStatusCode.OK);
        body!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(body["result"]!["content"]![0]!["text"]!.GetValue<string>())!["balanceMinor"]!.GetValue<long>().ShouldBe(12_345);
        var audit = await AuditAsync();
        audit["chainIntact"]!.GetValue<bool>().ShouldBeTrue();
        var entries = audit["entries"]!.AsArray();
        entries.Any(e => e!["method"]!.GetValue<string>() == "agent-token.issue" && e["agent"]!.GetValue<string>() == "ops-1").ShouldBeTrue();
        entries.Any(e => e!["tool"]?.GetValue<string>() == "get_wallet_balance" && e["agent"]!.GetValue<string>() == "agent-7" && e["outcome"]!.GetValue<string>() == "ok").ShouldBeTrue();
    }

    [Fact]
    public async Task An_agent_without_the_reconciliation_scope_is_refused_and_the_ledger_is_never_asked()
    {
        var token = await MintAsync("uk", [AgentScopes.BalanceRead]);
        var before = _methodsSeenByLedger.Count;

        var (_, body) = await McpAsync(token, Call("get_trial_balance", "{}"));

        body!["result"]!["isError"]!.GetValue<bool>().ShouldBeTrue();
        body["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldStartWith("forbidden");
        _methodsSeenByLedger.Count.ShouldBe(before);
        (await AuditAsync())["entries"]!.AsArray().Any(e => e!["tool"]?.GetValue<string>() == "get_trial_balance" && e["outcome"]!.GetValue<string>() == "denied").ShouldBeTrue();
    }

    [Fact]
    public async Task The_reconciliation_tools_answer_from_the_real_ledger()
    {
        var token = await MintAsync("uk", [AgentScopes.ReconciliationRead]);

        var (_, trial) = await McpAsync(token, Call("get_trial_balance", "{}"));
        var (_, ops) = await McpAsync(token, Call("get_ops_summary", "{}"));

        trial!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(trial["result"]!["content"]![0]!["text"]!.GetValue<string>())!["balanced"]!.GetValue<bool>().ShouldBeTrue();
        ops!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(ops["result"]!["content"]![0]!["text"]!.GetValue<string>())!["open"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public async Task An_agent_of_another_tenant_never_sees_this_tenants_money()
    {
        var customer = Guid.NewGuid();
        await FundAsync(customer, 99_999, "uk");
        var token = await MintAsync("us", [AgentScopes.BalanceRead]);

        var (_, body) = await McpAsync(token, Call("get_wallet_balance", $"{{\"customerId\":\"{customer}\",\"currency\":\"GBP\",\"tenant\":\"uk\"}}"));

        var wallet = JsonNode.Parse(body!["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        wallet["balanceMinor"]!.GetValue<long>().ShouldBe(0);
        wallet["tenantId"]!.GetValue<string>().ShouldBe("us");
    }

    [Fact]
    public async Task The_tools_only_ever_issue_GET_requests_to_the_ledger()
    {
        var customer = Guid.NewGuid();
        await FundAsync(customer, 500);
        var token = await MintAsync("uk", [.. AgentScopes.All]);
        _methodsSeenByLedger.Clear();

        foreach (var (tool, args) in new[]
        {
            ("get_wallet_balance", $"{{\"customerId\":\"{customer}\",\"currency\":\"GBP\"}}"),
            ("get_wallet_statement", $"{{\"customerId\":\"{customer}\",\"currency\":\"GBP\"}}"),
            ("get_trial_balance", "{}"),
            ("get_ops_summary", "{}"),
            ("explain_divergence", "{\"currency\":\"GBP\",\"reference\":\"abc\",\"asOf\":\"2026-03-02T09:00:00Z\"}"),
        })
        {
            (await McpAsync(token, Call(tool, args))).Body!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse(tool);
        }

        _methodsSeenByLedger.Count.ShouldBe(5);
        _methodsSeenByLedger.ShouldAllBe(m => m == "GET");
    }

    [Fact]
    public async Task Explain_divergence_reads_the_real_ledger_as_of_an_instant_and_says_when_the_bank_cannot_be_read()
    {
        var customer = Guid.NewGuid();
        await FundAsync(customer, 40_00);
        var token = await MintAsync("uk", [AgentScopes.ReconciliationRead]);
        var asOf = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O");

        var (_, body) = await McpAsync(token, Call("explain_divergence", $"{{\"currency\":\"GBP\",\"reference\":\"{Guid.NewGuid():N}\",\"asOf\":\"{asOf}\",\"maxEvents\":5}}"));

        body!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse(body.ToJsonString());
        var output = JsonNode.Parse(body["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        output["tenant"]!.GetValue<string>().ShouldBe("uk");
        output["balanceAsOf"]!["amountMinor"]!.GetValue<long>().ShouldBeLessThanOrEqualTo(-40_00);
        output["bankLine"]!["statement"]!.GetValue<string>().ShouldBe("unavailable");
        output["explanation"]!["likelyCause"]!.GetValue<string>().ShouldBe("bank_statement_unavailable");
        (await AuditAsync())["entries"]!.AsArray().Any(e => e!["tool"]?.GetValue<string>() == "explain_divergence" && e["outcome"]!.GetValue<string>() == "ok").ShouldBeTrue();
    }

    [Fact]
    public async Task Explain_divergence_reports_not_found_for_an_item_this_tenant_cannot_see()
    {
        var token = await MintAsync("us", [AgentScopes.ReconciliationRead]);

        var (_, body) = await McpAsync(token, Call("explain_divergence", $"{{\"itemId\":\"{Guid.NewGuid()}\"}}"));

        body!["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldStartWith("not_found");
    }

    [Fact]
    public async Task The_reader_refuses_to_write_even_if_asked()
    {
        using var guarded = new HttpClient(new GetOnlyHandler { InnerHandler = new Spy(_ledger.Server.CreateHandler(), _methodsSeenByLedger) }) { BaseAddress = new Uri("http://ledger") };
        var before = _methodsSeenByLedger.Count;

        await Should.ThrowAsync<InvalidOperationException>(() => guarded.PostAsync("/wallets/fund", new StringContent("{}")));
        await Should.ThrowAsync<InvalidOperationException>(() => guarded.DeleteAsync("/wallets/x"));

        _methodsSeenByLedger.Count.ShouldBe(before);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-token")]
    public async Task A_call_without_a_valid_agent_token_is_a_401_and_is_logged_as_anonymous(string? token)
    {
        var (status, _) = await McpAsync(token, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        status.ShouldBe(HttpStatusCode.Unauthorized);
        (await AuditAsync())["entries"]!.AsArray().Any(e => e!["agent"]!.GetValue<string>() == "anonymous" && e["outcome"]!.GetValue<string>() == "denied").ShouldBeTrue();
    }

    [Theory]
    [InlineData(LabRoles.Admin)]
    [InlineData(LabRoles.Operator)]
    [InlineData(LabRoles.Service)]
    [InlineData(LabRoles.Customer)]
    public async Task A_platform_token_is_not_an_agent_token(string role)
    {
        var (status, _) = await McpAsync(Issuer.Issue("someone", role, TimeSpan.FromMinutes(5), "uk").Value, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_agent_token_cannot_be_used_on_the_other_services()
    {
        var token = await MintAsync("uk", [AgentScopes.BalanceRead]);
        using var http = _ledger.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/ledger/trial-balance");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        (await http.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Only_staff_of_the_same_tenant_can_hand_out_agent_tokens()
    {
        async Task<HttpStatusCode> TryAsync(string bearer, string tenant, string[] scopes, int ttl)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/agent-tokens") { Content = JsonContent.Create(new { agentId = "agent-7", tenant, scopes, ttlMinutes = ttl }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return (await _client.SendAsync(request)).StatusCode;
        }

        (await TryAsync(Issuer.Issue("someone", LabRoles.Customer, TimeSpan.FromMinutes(5), "uk").Value, "uk", [AgentScopes.BalanceRead], 5)).ShouldBe(HttpStatusCode.Forbidden);
        (await TryAsync(Operator("uk"), "us", [AgentScopes.BalanceRead], 5)).ShouldBe(HttpStatusCode.Forbidden);
        (await TryAsync(Operator("uk"), "uk", ["ledger:everything:write"], 5)).ShouldBe(HttpStatusCode.BadRequest);
        (await TryAsync(Operator("uk"), "uk", [AgentScopes.BalanceRead], 600)).ShouldBe(HttpStatusCode.BadRequest);
        (await TryAsync(Operator("uk"), "uk", [AgentScopes.BalanceRead], 5)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public void The_service_refuses_to_start_without_a_signing_key()
    {
        using var open = new WebApplicationFactory<Program>();

        Should.Throw<InvalidOperationException>(() => open.CreateClient()).Message.ShouldContain("Auth:SigningKey");
    }
}
