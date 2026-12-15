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
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.AgentTools.IntegrationTests;

public sealed class Es256LedgerTests
{
    private static readonly AuthSettings Settings = new(new string('k', 48));
    private static readonly TokenIssuer Issuer = new(Settings, TimeProvider.System);
    private static readonly Es256KeyRing Ring = new([Es256KeyRing.Generate("a1")], "a1");

    private static WebApplicationFactory<ledger::Program> Ledger(string? sharedKeyRoles) =>
        new WebApplicationFactory<ledger::Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey);
            b.UseSetting(AuthExtensions.JwksUrlSetting, "http://identity.test" + AuthExtensions.JwksPath);
            if (sharedKeyRoles is not null)
            {
                b.UseSetting(AuthExtensions.SharedKeyRolesSetting, sharedKeyRoles);
            }

            b.ConfigureServices(services =>
            {
                services.RemoveAll<IJwksSource>();
                services.AddSingleton<IJwksSource>(new LocalJwksSource(Ring));
            });
        });

    private static async Task<bool> TrialBalanceIsErrorAsync(WebApplicationFactory<ledger::Program> ledgerFactory)
    {
        _ = ledgerFactory.Server;
        using var tools = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey);
            b.ConfigureServices(services => services.AddHttpClient<ILedgerReader, HttpLedgerReader>()
                .ConfigurePrimaryHttpMessageHandler(() => ledgerFactory.Server.CreateHandler()));
        });
        using var client = tools.CreateClient();

        using var mint = new HttpRequestMessage(HttpMethod.Post, "/agent-tokens")
        {
            Content = JsonContent.Create(new { agentId = "agent-7", tenant = "uk", scopes = new[] { AgentScopes.ReconciliationRead }, ttlMinutes = 10 }),
        };
        mint.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Issuer.Issue("ops-1", LabRoles.Operator, TimeSpan.FromMinutes(5), "uk").Value);
        var minted = await client.SendAsync(mint);
        minted.StatusCode.ShouldBe(HttpStatusCode.OK);
        var agentToken = (await minted.Content.ReadFromJsonAsync<JsonObject>())!["token"]!.GetValue<string>();

        using var call = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"get_trial_balance\",\"arguments\":{}}}", Encoding.UTF8, "application/json"),
        };
        call.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        var body = JsonNode.Parse(await (await client.SendAsync(call)).Content.ReadAsStringAsync())!;
        return body["result"]!["isError"]!.GetValue<bool>();
    }

    [Fact]
    public async Task A_ledger_validating_es256_that_admits_shared_key_operators_still_answers_the_agent_tools()
    {
        using var ledgerFactory = Ledger($"{LabRoles.Service},{LabRoles.Operator}");

        (await TrialBalanceIsErrorAsync(ledgerFactory)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_ledger_validating_es256_with_the_default_roles_refuses_the_agent_tools_operator_token()
    {
        using var ledgerFactory = Ledger(null);

        (await TrialBalanceIsErrorAsync(ledgerFactory)).ShouldBeTrue();
    }
}
