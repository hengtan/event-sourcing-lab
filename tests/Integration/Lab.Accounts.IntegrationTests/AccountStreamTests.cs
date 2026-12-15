using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.IntegrationTests;

public sealed class AccountStreamTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private readonly WebApplicationFactory<Program> _factory;

    public AccountStreamTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Streams:HeartbeatSeconds", "0.2")
            .UseSetting("Streams:MaxPerCustomer", "2"));

    private static string Token(string subject, string role = LabRoles.Customer, string? tenant = "default", TimeSpan? lifetime = null) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, lifetime ?? TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Write(string url, string token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static async Task<(Guid Holder, Guid Account, string Token)> OpenAsync(HttpClient client, string tenant = "default")
    {
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString(), tenant: tenant);
        var response = await client.SendAsync(Write("/accounts", token, new OpenAccountRequest(holder, "BRL")));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (holder, (await response.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId, token);
    }

    private static async Task DepositAsync(HttpClient client, Guid account, string token, decimal amount) =>
        (await client.SendAsync(Write($"/accounts/{account}/deposits", token, new MoneyRequest(amount)))).StatusCode.ShouldBe(HttpStatusCode.OK);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static AccountChangedEvent Payload(SseMessage message) =>
        JsonSerializer.Deserialize<AccountChangedEvent>(message.Data, Json)!;

    [Fact]
    public async Task Without_a_token_the_stream_is_a_401()
    {
        using var client = _factory.CreateClient();

        using var stream = await SseReader.OpenAsync(client, $"/accounts/{Guid.NewGuid()}/stream");

        stream.Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unknown_account_is_a_404_another_customer_a_403_and_another_tenant_a_404()
    {
        using var client = _factory.CreateClient();
        var (_, account, _) = await OpenAsync(client);

        using var unknown = await SseReader.OpenAsync(client, $"/accounts/{Guid.NewGuid()}/stream", Token(Guid.NewGuid().ToString()));
        using var intruder = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", Token(Guid.NewGuid().ToString()));
        using var otherTenant = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", Token(Guid.NewGuid().ToString(), tenant: "uk"));

        unknown.Status.ShouldBe(HttpStatusCode.NotFound);
        intruder.Status.ShouldBe(HttpStatusCode.Forbidden);
        otherTenant.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_revoked_token_is_a_401_and_a_token_revoked_mid_stream_ends_the_stream()
    {
        using var client = _factory.CreateClient();
        var (holder, account, _) = await OpenAsync(client);
        var revoked = Token(holder.ToString());
        var live = Token(holder.ToString());
        var store = _factory.Services.GetRequiredService<ITokenRevocationStore>();
        await store.RevokeAsync(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(revoked).Id, DateTimeOffset.UtcNow.AddMinutes(5), default);

        using var refused = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", revoked);
        using var open = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", live);
        await store.RevokeAsync(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(live).Id, DateTimeOffset.UtcNow.AddMinutes(5), default);

        refused.Status.ShouldBe(HttpStatusCode.Unauthorized);
        open.Status.ShouldBe(HttpStatusCode.OK);
        var end = await Until(open, m => m.Event == "end");
        end.Data.ShouldBe("{\"reason\":\"revoked\"}");
        (await open.EndedAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task The_current_state_arrives_first_and_every_deposit_after_it_with_the_revision_as_the_id()
    {
        using var client = _factory.CreateClient();
        var (_, account, token) = await OpenAsync(client);
        await DepositAsync(client, account, token, 100m);
        await WaitForStatement(client, account, token, 100m);

        using var stream = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);
        stream.Status.ShouldBe(HttpStatusCode.OK);
        stream.Response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");
        var first = await stream.NextEventAsync();
        await DepositAsync(client, account, token, 50m);
        var second = await Until(stream, m => m.Event == "balance" && Payload(m).Balance == 150m);

        first.Event.ShouldBe("balance");
        Payload(first).Balance.ShouldBe(100m);
        Payload(first).Currency.ShouldBe("BRL");
        first.Id.ShouldBe(Payload(first).Revision.ToString());
        Payload(second).Revision.ShouldBeGreaterThan(Payload(first).Revision);
        second.Id.ShouldBe(Payload(second).Revision.ToString());
        Payload(second).OccurredAt.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task A_reconnect_with_the_last_event_id_gets_the_current_state_only_when_it_is_newer()
    {
        using var client = _factory.CreateClient();
        var (_, account, token) = await OpenAsync(client);
        await DepositAsync(client, account, token, 100m);
        await WaitForStatement(client, account, token, 100m);
        string revision;
        using (var first = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token))
        {
            revision = (await first.NextEventAsync()).Id!;
        }

        using var caughtUp = await OpenWhenSlotFree(client, account, token, revision);
        using var behind = await OpenWhenSlotFree(client, account, token, "0");

        var replayed = await behind.NextEventAsync();
        Payload(replayed).Balance.ShouldBe(100m);
        var silence = await caughtUp.NextAsync();
        silence.IsComment.ShouldBeTrue();
        await DepositAsync(client, account, token, 25m);
        var next = await Until(caughtUp, m => !m.IsComment);
        Payload(next).Balance.ShouldBe(125m);
        long.Parse(next.Id!).ShouldBeGreaterThan(long.Parse(revision));
    }

    [Fact]
    public async Task A_quiet_stream_sends_heartbeat_comments()
    {
        using var client = _factory.CreateClient();
        var (_, account, token) = await OpenAsync(client);

        using var stream = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);

        var beat = await Until(stream, m => m.Comment == "heartbeat");
        beat.IsComment.ShouldBeTrue();
    }

    [Fact]
    public async Task A_customer_holds_at_most_the_configured_number_of_streams_and_a_closed_one_frees_a_slot()
    {
        using var client = _factory.CreateClient();
        var (_, account, token) = await OpenAsync(client);
        var other = await OpenAsync(client);

        var one = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);
        using var two = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);
        using var third = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);
        using var someoneElse = await SseReader.OpenAsync(client, $"/accounts/{other.Account}/stream", other.Token);

        one.Status.ShouldBe(HttpStatusCode.OK);
        two.Status.ShouldBe(HttpStatusCode.OK);
        third.Status.ShouldBe(HttpStatusCode.TooManyRequests);
        (await third.Response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe("stream.too_many");
        someoneElse.Status.ShouldBe(HttpStatusCode.OK);

        one.Dispose();
        var again = await OpenWhenSlotFree(client, account, token);
        again.Dispose();
    }

    [Fact]
    public async Task The_stream_ends_when_the_token_expires()
    {
        using var client = _factory.CreateClient();
        var (holder, account, _) = await OpenAsync(client);
        var shortLived = Token(holder.ToString(), lifetime: TimeSpan.FromSeconds(2));

        using var stream = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", shortLived);

        stream.Status.ShouldBe(HttpStatusCode.OK);
        var end = await Until(stream, m => m.Event == "end", TimeSpan.FromSeconds(10));
        end.Data.ShouldBe("{\"reason\":\"token_expired\"}");
        (await stream.EndedAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task An_open_stream_counts_in_the_gauge_a_live_deposit_records_its_delivery_latency_and_a_disconnect_takes_the_count_back()
    {
        using var metrics = new MetricRecorder();
        var service = $"accounts-{Guid.NewGuid():N}";
        await using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Otel:ServiceName", service));
        using var client = factory.CreateClient();
        var (_, account, token) = await OpenAsync(client);
        await DepositAsync(client, account, token, 10m);
        await WaitForStatement(client, account, token, 10m);

        var stream = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);
        var initial = await stream.NextEventAsync();
        metrics.Sum("lab.sse.open_streams", "service", service).ShouldBe(1);
        var opened = metrics.Of("lab.sse.open_streams", "service", service)[0];
        opened.Tags["stream"].ShouldBe("account");
        opened.Tags["tenant"].ShouldBe("default");
        await DepositAsync(client, account, token, 5m);
        await Until(stream, m => m.Event == "balance" && Payload(m).Balance == 15m);

        await Eventually.Satisfies(() => Task.FromResult(metrics.Of("lab.sse.delivery_latency", "service", service).Count), n => n == 1);
        var delivered = metrics.Of("lab.sse.delivery_latency", "service", service).Single();
        delivered.Tags["stream"].ShouldBe("account");
        delivered.Value.ShouldBeGreaterThanOrEqualTo(0);
        delivered.Value.ShouldBeLessThan(15);
        Payload(initial).Balance.ShouldBe(10m);

        stream.Dispose();
        await Eventually.Satisfies(() => Task.FromResult(metrics.Sum("lab.sse.open_streams", "service", service)), n => n == 0);
    }

    private static Task<SseReader> OpenWhenSlotFree(HttpClient client, Guid account, string token, string? lastEventId = null) =>
        Eventually.AsyncValue(async () =>
        {
            var attempt = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token, lastEventId);
            if (attempt.Status == HttpStatusCode.OK)
            {
                return attempt;
            }

            attempt.Dispose();
            return null;
        });

    private static async Task<SseMessage> Until(SseReader stream, Func<SseMessage, bool> match, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            cts.Token.ThrowIfCancellationRequested();
            var message = await stream.NextAsync(timeout ?? TimeSpan.FromSeconds(15));
            if (match(message))
            {
                return message;
            }
        }
    }

    private static async Task WaitForStatement(HttpClient client, Guid account, string token, decimal balance) =>
        await Eventually.Satisfies(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/accounts/{account}/statement");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request);
            return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<StatementResponse>())!.Balance : -1m;
        }, b => b == balance);
}
