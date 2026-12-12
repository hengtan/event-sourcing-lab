using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Api;
using Lab.Accounts.Contracts;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Lab.Accounts.IntegrationTests;

public sealed class SeedClockTests
{
    private static readonly DateTimeOffset Past = new(2026, 3, 1, 9, 30, 0, TimeSpan.Zero);

    private static WebApplicationFactory<Program> Factory(bool enabled) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting(SeedClockOptions.EnabledKey, enabled ? "true" : "false"));

    private static HttpRequestMessage Post(string url, object body, string? clock = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (clock is not null)
        {
            request.Headers.Add(SeedClockOptions.Header, clock);
        }

        return request;
    }

    private static async Task<AccountResponse> OpenAsync(HttpClient client, string? clock)
    {
        var response = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "GBP"), clock));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private static async Task<StatementResponse> StatementAsync(HttpClient client, Guid id, int lines) =>
        await Eventually.AsyncValue(async () =>
        {
            var response = await client.GetAsync($"/accounts/{id}/statement");
            var statement = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<StatementResponse>() : null;
            return statement is { } s && s.Lines.Count >= lines ? s : null;
        });

    [Fact]
    public async Task With_the_clock_disabled_the_header_is_ignored_and_the_event_gets_the_real_time()
    {
        await using var factory = Factory(enabled: false);
        using var client = factory.CreateClient();
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var account = await OpenAsync(client, Past.ToString("O"));
        (await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(10m), Past.AddDays(1).ToString("O")))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var statement = await StatementAsync(client, account.AccountId, 2);

        statement.Lines.ShouldAllBe(l => l.At >= before && l.At <= DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task With_the_clock_enabled_events_carry_the_simulated_time_and_time_travel_agrees()
    {
        await using var factory = Factory(enabled: true);
        using var client = factory.CreateClient();
        var account = await OpenAsync(client, Past.ToString("O"));
        (await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), Past.AddDays(1).ToString("O")))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Post($"/accounts/{account.AccountId}/withdrawals", new MoneyRequest(30m), Past.AddDays(5).ToString("O")))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var statement = await StatementAsync(client, account.AccountId, 3);
        var at = Uri.EscapeDataString(Past.AddDays(2).ToString("O"));
        var balanceThen = await client.GetFromJsonAsync<BalanceAtResponse>($"/accounts/{account.AccountId}/balance-at?at={at}");

        statement.Lines.Select(l => l.At).ShouldBe([Past, Past.AddDays(1), Past.AddDays(5)]);
        balanceThen!.Balance.ShouldBe(100m);
    }

    [Fact]
    public async Task A_time_that_goes_back_for_the_same_account_is_refused_and_changes_nothing()
    {
        await using var factory = Factory(enabled: true);
        using var client = factory.CreateClient();
        var account = await OpenAsync(client, Past.ToString("O"));
        (await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), Past.AddDays(3).ToString("O")))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var back = await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(5m), Past.AddDays(1).ToString("O")));
        var same = await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(7m), Past.AddDays(3).ToString("O")));

        back.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await back.Content.ReadAsStringAsync()).ShouldContain("seed_clock.rejected");
        same.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}/ledger"))!.Balance.ShouldBe(107m);
    }

    [Fact]
    public async Task The_future_and_garbage_are_refused()
    {
        await using var factory = Factory(enabled: true);
        using var client = factory.CreateClient();

        var future = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "GBP"), DateTimeOffset.UtcNow.AddDays(2).ToString("O")));
        var garbage = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "GBP"), "yesterday-ish"));

        future.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        garbage.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void A_proxied_or_external_caller_is_refused_by_the_gate()
    {
        var gate = new SeedClockGate(TimeProvider.System);
        var when = Past.ToString("O");

        gate.Evaluate(when, forwarded: true, IPAddress.Loopback, null).Accepted.ShouldBeFalse();
        gate.Evaluate(when, forwarded: false, IPAddress.Parse("203.0.113.9"), null).Accepted.ShouldBeFalse();
        gate.Evaluate(when, forwarded: false, IPAddress.Parse("10.77.77.5"), null).Accepted.ShouldBeTrue();
        gate.Evaluate(when, forwarded: false, IPAddress.Parse("172.20.0.9"), null).Accepted.ShouldBeTrue();
        gate.Evaluate(when, forwarded: false, IPAddress.Parse("172.40.0.9"), null).Accepted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public void The_production_host_refuses_the_seed_clock_unless_the_demo_flag_is_set(bool enabled, bool demo, bool starts)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SeedClockOptions.EnabledKey] = enabled.ToString(),
            [SeedClockOptions.DemoKey] = demo.ToString(),
        }).Build();

        var attempt = () => SeedClockOptions.Validate(configuration, production: true);

        if (starts)
        {
            attempt();
        }
        else
        {
            Should.Throw<InvalidOperationException>(attempt).Message.ShouldContain(SeedClockOptions.DemoKey);
        }
    }

    [Fact]
    public void Outside_production_the_clock_needs_no_demo_flag()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [SeedClockOptions.EnabledKey] = "true" }).Build();

        Should.NotThrow(() => SeedClockOptions.Validate(configuration, production: false));
    }

    [Fact]
    public void The_production_host_does_not_start_with_the_seed_clock_and_no_demo_flag()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Production")
            .UseSetting(SeedClockOptions.EnabledKey, "true"));

        var start = () => factory.CreateClient();

        Should.Throw<InvalidOperationException>(start).Message.ShouldContain(SeedClockOptions.DemoKey);
    }
}
