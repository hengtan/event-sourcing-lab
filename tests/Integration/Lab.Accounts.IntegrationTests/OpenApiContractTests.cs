using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Accounts.IntegrationTests;

public class OpenApiContractTests
{
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EventSourcingLab.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("EventSourcingLab.sln was not found above the test output.");
    }

    [Fact]
    public async Task The_committed_accounts_contract_is_exactly_what_the_api_publishes()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        var live = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;
        var committed = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "contracts", "openapi", "accounts.json")))!;

        JsonNode.DeepEquals(live, committed).ShouldBeTrue("contracts/openapi/accounts.json is stale. Run `make openapi` and commit the result.");
    }

    [Fact]
    public async Task Every_write_that_needs_an_idempotency_key_says_so_in_the_contract()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var live = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;

        foreach (var path in new[] { "/accounts", "/accounts/{id}/deposits", "/accounts/{id}/withdrawals" })
        {
            var parameters = live["paths"]![path]!["post"]!["parameters"]!.AsArray();
            var key = parameters.Single(p => p!["name"]!.GetValue<string>() == "Idempotency-Key")!;
            key["required"]!.GetValue<bool>().ShouldBeTrue($"{path} must require the key");
        }
    }

    [Fact]
    public async Task The_contract_names_no_server_so_the_client_chooses_where_to_connect()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        var live = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;

        live["servers"].ShouldBeNull();
    }
}
