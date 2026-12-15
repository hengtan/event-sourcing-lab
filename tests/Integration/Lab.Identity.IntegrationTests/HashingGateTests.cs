using System.Net;
using Lab.Identity.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Identity.IntegrationTests;

public sealed class HashingGateTests
{
    [Fact]
    public async Task A_burst_of_sign_ins_past_the_gate_gets_503_with_retry_after_and_never_a_500()
    {
        await using var factory = Harness.IdentityFactory(new()
        {
            ["PasswordHashing:Gate:MaxConcurrent"] = "1",
            ["PasswordHashing:Gate:MaxQueued"] = "0",
            ["PasswordHashing:Gate:QueueWaitMs"] = "0",
            ["PasswordHashing:Gate:RetryAfterSeconds"] = "2",
        });
        using var client = factory.CreateClient();
        await Harness.RegisterConfirmedAsync(client, "burst@example.com");

        var responses = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Harness.LoginRawAsync(client, "burst@example.com")));

        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.ServiceUnavailable);
        var refused = responses.Where(r => r.StatusCode == HttpStatusCode.ServiceUnavailable).ToArray();
        refused.ShouldNotBeEmpty();
        responses.ShouldContain(r => r.StatusCode == HttpStatusCode.OK);
        refused.ShouldAllBe(r => r.Headers.RetryAfter!.Delta == TimeSpan.FromSeconds(2));
        (await refused[0].Content.ReadAsStringAsync()).ShouldContain(Lab.Identity.HashingGate.SaturatedCode);
        factory.Services.GetRequiredService<Lab.Identity.HashingGate>().PeakRunning.ShouldBe(1);

        (await Harness.LoginRawAsync(client, "burst@example.com")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public void The_gate_is_sized_from_the_cores_and_the_memory_budget_unless_set()
    {
        var parameters = new Lab.Identity.Argon2Parameters(65_536, 3, 4);
        var sized = PasswordHashing.GateFrom(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PasswordHashing:Gate:MemoryBudgetMiB"] = "128",
        }).Build(), parameters);

        sized.MaxConcurrent.ShouldBe(Math.Min(Environment.ProcessorCount, 2));
        sized.MaxQueued.ShouldBe(sized.MaxConcurrent * 4);

        Should.Throw<InvalidOperationException>(() => PasswordHashing.GateFrom(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PasswordHashing:Gate:MaxConcurrent"] = "0",
        }).Build(), parameters));
    }
}
