using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Application;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.IntegrationTests;

public sealed class ThrottlingTests
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static WebApplicationFactory<Program> Factory(Dictionary<string, string?> config, Action<IServiceCollection>? services = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey);
            foreach (var (key, value) in config)
            {
                b.UseSetting(key, value);
            }

            if (services is not null)
            {
                b.ConfigureServices(services);
            }
        });

    private static string Token(string subject, string role = LabRoles.Customer) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), "default").Value;

    private static HttpRequestMessage Send(HttpMethod method, string url, string token, object? body = null, bool write = false)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (write)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task<Guid> OpenAsync(HttpClient client, Guid holder, string token)
    {
        var response = await client.SendAsync(Send(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(holder, "BRL"), write: true));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
    }

    [Fact]
    public async Task Writes_beyond_the_write_limit_are_a_429_with_retry_after_while_reads_and_other_customers_are_untouched()
    {
        using var factory = Factory(new() { ["RateLimit:Write:Permit"] = "3", ["RateLimit:Write:WindowSeconds"] = "60" });
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString());
        var account = await OpenAsync(client, holder, token);

        (await client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(10m), write: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(10m), write: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var limited = await client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(10m), write: true));

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 60);
        limited.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var body = await limited.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe("rate_limited");
        body.GetProperty("retryAfterSeconds").GetInt32().ShouldBe((int)limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        (await client.SendAsync(Send(HttpMethod.Get, $"/accounts/{account}/ledger", token))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var other = Guid.NewGuid();
        await OpenAsync(client, other, Token(other.ToString()));
    }

    [Fact]
    public async Task A_service_token_is_never_throttled_and_health_and_streams_are_exempt()
    {
        using var factory = Factory(new() { ["RateLimit:Write:Permit"] = "1", ["RateLimit:Global:Permit"] = "2", ["Streams:HeartbeatSeconds"] = "0.2" });
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var service = Token("transfers", LabRoles.Service);
        var account = await OpenAsync(client, holder, service);

        for (var i = 0; i < 6; i++)
        {
            (await client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", service, new MoneyRequest(1m), write: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var customer = Token(holder.ToString());
        for (var i = 0; i < 4; i++)
        {
            using var stream = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", customer);
            stream.Status.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer()
    {
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        using var factory = Factory(
            new() { ["Capacity:WriteConcurrency"] = "1", ["Capacity:QueueWaitMs"] = "100" },
            services => services.AddSingleton<ICommandHandler<DepositCommand, Unit>>(new GatedDeposit(entered, gate)));
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString());
        var account = await OpenAsync(client, holder, token);

        var slow = client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(5m), write: true));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var refused = await client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(5m), write: true));
        var waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeGreaterThanOrEqualTo(1);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe("service_saturated");
        waited.ShouldBeLessThan(TimeSpan.FromSeconds(3));
        (await client.SendAsync(Send(HttpMethod.Get, $"/accounts/{account}/ledger", token))).StatusCode.ShouldBe(HttpStatusCode.OK);

        gate.SetResult();
        (await slow).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Send(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(5m), write: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_bad_capacity_or_limit_configuration_stops_the_service_from_starting()
    {
        foreach (var config in new[] { new Dictionary<string, string?> { ["Capacity:WriteConcurrency"] = "0" }, new() { ["RateLimit:Write:Permit"] = "0" } })
        {
            using var factory = Factory(config);

            await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                using var client = factory.CreateClient();
                await client.GetAsync("/health");
            });
        }
    }

    private sealed class GatedDeposit(TaskCompletionSource entered, TaskCompletionSource gate) : ICommandHandler<DepositCommand, Unit>
    {
        public async Task<Result<Unit>> HandleAsync(DepositCommand command, CancellationToken ct)
        {
            entered.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return Unit.Value;
        }
    }
}
