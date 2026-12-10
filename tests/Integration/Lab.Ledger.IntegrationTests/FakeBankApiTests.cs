using System.Net;
using System.Net.Http.Json;
using Lab.Banking;
using Lab.FakeBank.Api;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Ledger.IntegrationTests;

public sealed class FakeBankApiTests : IClassFixture<WebApplicationFactory<FakeBankEngine>>
{
    private readonly WebApplicationFactory<FakeBankEngine> _factory;

    public FakeBankApiTests(WebApplicationFactory<FakeBankEngine> factory) =>
        _factory = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Bank:ApiKey", "k");
            b.UseSetting("Dispatch:IntervalMs", "3600000");
        });

    private HttpClient Client(string? key = "k")
    {
        var client = _factory.CreateClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
        }

        return client;
    }

    private static BankTransferRequest Request(string reference, long amount = 100, string destination = "GB00") =>
        new(reference, "uk", "GBP", amount, destination);

    [Fact]
    public async Task Every_route_needs_the_api_key()
    {
        using var client = Client(null);

        (await client.PostAsJsonAsync("/transfers", Request("a"), BankJson.Options)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/transfers/a")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/_stats")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsync("/_flush", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Client("wrong").GetAsync("/_stats")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Creating_the_same_reference_twice_returns_the_same_transfer()
    {
        using var client = Client();
        var reference = Guid.NewGuid().ToString("N");

        var first = await client.PostAsJsonAsync("/transfers", Request(reference), BankJson.Options);
        var second = await client.PostAsJsonAsync("/transfers", Request(reference), BankJson.Options);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await second.Content.ReadFromJsonAsync<BankTransfer>(BankJson.Options))!.TransferId
            .ShouldBe((await first.Content.ReadFromJsonAsync<BankTransfer>(BankJson.Options))!.TransferId);
    }

    [Fact]
    public async Task Reusing_a_reference_for_another_amount_is_a_conflict()
    {
        using var client = Client();
        var reference = Guid.NewGuid().ToString("N");
        await client.PostAsJsonAsync("/transfers", Request(reference, 100), BankJson.Options);

        (await client.PostAsJsonAsync("/transfers", Request(reference, 999), BankJson.Options)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData(0, "GB00")]
    [InlineData(100, "")]
    [InlineData(100, "closed-1")]
    public async Task A_request_the_bank_will_never_accept_is_a_422(long amount, string destination)
    {
        using var client = Client();

        (await client.PostAsJsonAsync("/transfers", Request(Guid.NewGuid().ToString("N"), amount, destination), BankJson.Options)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task A_transfer_can_be_read_back_and_an_unknown_one_is_404()
    {
        using var client = Client();
        var reference = Guid.NewGuid().ToString("N");
        await client.PostAsJsonAsync("/transfers", Request(reference), BankJson.Options);

        var found = await client.GetFromJsonAsync<BankTransfer>($"/transfers/{reference}", BankJson.Options);

        found!.Reference.ShouldBe(reference);
        (await client.GetAsync("/transfers/nope")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_same_seed_gives_the_same_faults()
    {
        var outcomes = new List<string>();
        foreach (var _ in new[] { 1, 2 })
        {
            var engine = new FakeBankEngine(TimeProvider.System);
            engine.Configure(new ChaosSettings { Seed = 42, RejectRate = 0.5 });
            outcomes.Add(string.Join(",", Enumerable.Range(0, 40).Select(i => engine.Create(Request($"r{i}")).Record!.FinalStatus)));
        }

        outcomes[0].ShouldBe(outcomes[1]);
        outcomes[0].ShouldContain("Failed");
        outcomes[0].ShouldContain("Settled");
        await Task.CompletedTask;
    }
}
