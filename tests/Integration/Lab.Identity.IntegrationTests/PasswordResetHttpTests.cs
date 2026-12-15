using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.Identity.Host;
using Lab.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Identity.IntegrationTests;

public sealed class PasswordResetHttpTests
{
    private const string NewPassword = "a brand new long password";

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static async Task<JsonElement> OutboxAsync(HttpClient client, string email) =>
        await client.GetFromJsonAsync<JsonElement>($"/dev/outbox?to={Uri.EscapeDataString(email)}");

    [Fact]
    public async Task The_whole_path_ends_every_session_in_identity_and_in_accounts_and_the_new_password_signs_in()
    {
        var shared = new InMemoryTokenRevocationStore(TimeProvider.System);
        using var identityFactory = Harness.IdentityFactory(revocations: shared);
        using var accountsFactory = Harness.AccountsFactory(shared);
        using var identity = identityFactory.CreateClient();
        using var accounts = accountsFactory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(identity, email);
        var first = await Harness.LoginAsync(identity, email);
        var second = await Harness.LoginAsync(identity, email);
        (await accounts.SendAsync(Harness.Authed(HttpMethod.Get, "/accounts", first.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Harness.RequestResetRawAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Harness.ResetRawAsync(identity, await Harness.ResetTokenAsync(identity, email), NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", first.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", second.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await accounts.SendAsync(Harness.Authed(HttpMethod.Get, "/accounts", first.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.RefreshRawAsync(identity, first.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.RefreshRawAsync(identity, second.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.LoginRawAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var fresh = await Harness.LoginAsync(identity, email, NewPassword);
        (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", fresh.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await OutboxAsync(identity, email)).EnumerateArray().Last().GetProperty("kind").GetString().ShouldBe("PasswordChanged");
    }

    [Fact]
    public async Task The_request_answers_202_with_the_same_body_for_known_unknown_and_pending_addresses()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var known = NewEmail();
        var pending = NewEmail();
        await Harness.RegisterConfirmedAsync(client, known);
        await Harness.RegisterAsync(client, pending);

        var answers = new[]
        {
            await Harness.RequestResetRawAsync(client, known),
            await Harness.RequestResetRawAsync(client, NewEmail()),
            await Harness.RequestResetRawAsync(client, pending),
        };

        answers.ShouldAllBe(a => a.StatusCode == HttpStatusCode.Accepted);
        (await Task.WhenAll(answers.Select(a => a.Content.ReadAsStringAsync()))).Distinct().Count().ShouldBe(1);
        (await OutboxAsync(client, known)).EnumerateArray().Last().GetProperty("kind").GetString().ShouldBe("PasswordReset");
        (await OutboxAsync(client, pending)).EnumerateArray().Select(m => m.GetProperty("kind").GetString()).ShouldBe(["Confirmation"]);
    }

    [Fact]
    public async Task A_known_and_an_unknown_address_cost_the_same_order_of_time()
    {
        const int samples = 9;
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var existing = new List<string>();
        for (var i = 0; i < samples + 1; i++)
        {
            var email = NewEmail();
            await Harness.RegisterConfirmedAsync(client, email);
            existing.Add(email);
        }

        await Harness.RequestResetRawAsync(client, NewEmail());
        await Harness.RequestResetRawAsync(client, existing[samples]);

        async Task<double> Time(string email)
        {
            var started = Stopwatch.GetTimestamp();
            (await Harness.RequestResetRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        var unknownTimings = new List<double>();
        var knownTimings = new List<double>();
        for (var i = 0; i < samples; i++)
        {
            if (i % 2 == 0)
            {
                unknownTimings.Add(await Time(NewEmail()));
                knownTimings.Add(await Time(existing[i]));
            }
            else
            {
                knownTimings.Add(await Time(existing[i]));
                unknownTimings.Add(await Time(NewEmail()));
            }
        }

        var unknown = unknownTimings.Order().ElementAt(samples / 2);
        var known = knownTimings.Order().ElementAt(samples / 2);

        (unknown / known).ShouldBeInRange(0.4, 2.5);
    }

    [Fact]
    public async Task A_bad_token_and_a_weak_password_answer_with_problems_and_the_token_survives_the_weak_one()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(client, email);
        await Harness.RequestResetRawAsync(client, email);
        var token = await Harness.ResetTokenAsync(client, email);

        var weak = await Harness.ResetRawAsync(client, token, "short");
        var bad = await Harness.ResetRawAsync(client, "not-a-token", NewPassword);

        weak.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        bad.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe(IdentityService.InvalidResetCode);
        (await Harness.ResetRawAsync(client, token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Harness.ResetRawAsync(client, token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_per_address_cap_answers_429_with_retry_after_for_a_known_and_an_unknown_address_alike()
    {
        using var factory = Harness.IdentityFactory(new() { ["Auth:PasswordResetMaxPerHour"] = "2" });
        using var client = factory.CreateClient();
        var known = NewEmail();
        var stranger = NewEmail();
        await Harness.RegisterConfirmedAsync(client, known);
        for (var i = 0; i < 2; i++)
        {
            (await Harness.RequestResetRawAsync(client, known)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await Harness.RequestResetRawAsync(client, stranger)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var a = await Harness.RequestResetRawAsync(client, known);
        var b = await Harness.RequestResetRawAsync(client, stranger);

        a.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        b.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        a.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(3500, 3600);
        static async Task<string> Shape(HttpResponseMessage r)
        {
            var body = await r.Content.ReadFromJsonAsync<JsonElement>();
            return $"{body.GetProperty("title").GetString()}|{body.GetProperty("detail").GetString()}";
        }

        (await Shape(a)).ShouldBe(await Shape(b));
        (await OutboxAsync(client, known)).EnumerateArray().Count(m => m.GetProperty("kind").GetString() == "PasswordReset").ShouldBe(2);
    }

    [Fact]
    public async Task Both_endpoints_are_limited_per_ip_and_another_ip_still_gets_through()
    {
        using var factory = Harness.IdentityFactory(new()
        {
            ["RateLimit:PasswordResetRequest:Permit"] = "2",
            ["RateLimit:PasswordReset:Permit"] = "2",
        });
        using var client = factory.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            (await Harness.RequestResetRawAsync(client, NewEmail(), ip: "203.0.113.70")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await Harness.ResetRawAsync(client, "guess", NewPassword, ip: "203.0.113.70")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await Harness.RequestResetRawAsync(client, NewEmail(), ip: "203.0.113.70")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await Harness.ResetRawAsync(client, "guess", NewPassword, ip: "203.0.113.70")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await Harness.RequestResetRawAsync(client, NewEmail(), ip: "203.0.113.71")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Harness.ResetRawAsync(client, "guess", NewPassword, ip: "203.0.113.71")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}

public sealed class PendingAccountSweepHttpTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    [Fact]
    public async Task The_host_runs_the_sweeper_and_an_old_pending_address_can_sign_up_and_confirm_again()
    {
        var clock = new TestClock();
        using var factory = Harness.IdentityFactory(clock: clock);
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterAsync(client, email);
        var firstToken = await Harness.ConfirmationTokenAsync(client, email);
        factory.Services.GetServices<IHostedService>().OfType<PendingAccountSweeper>().ShouldHaveSingleItem();
        clock.Advance(TimeSpan.FromDays(PendingSweepSettings.DefaultDays) + TimeSpan.FromMinutes(1));

        (await factory.Services.GetRequiredService<IdentityService>().PurgePendingAccountsAsync(TimeSpan.FromDays(PendingSweepSettings.DefaultDays), CancellationToken.None)).ShouldBe(1);

        (await Harness.ConfirmRawAsync(client, firstToken)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await Harness.RegisterConfirmedAsync(client, email);
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_sweeper_deletes_at_start_and_then_on_every_tick()
    {
        var clock = new TestClock();
        var store = new InMemoryCustomerStore();
        var identity = new IdentityService(store, new TokenIssuer(new AuthSettings(Harness.SigningKey), clock), clock);
        var old = NewEmail();
        await identity.RegisterAsync(old, Harness.Password, CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(8));
        using var sweeper = new PendingAccountSweeper(identity, new PendingSweepSettings(TimeSpan.FromDays(7), TimeSpan.FromMilliseconds(50)), clock, NullLogger<PendingAccountSweeper>.Instance);

        await sweeper.StartAsync(CancellationToken.None);
        await Eventually.Satisfies(() => Task.FromResult(sweeper.Runs), runs => runs >= 1);
        (await store.FindByEmailAsync(old, CancellationToken.None)).ShouldBeNull();
        var late = NewEmail();
        await identity.RegisterAsync(late, Harness.Password, CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(8));
        await Eventually.Satisfies(() => store.FindByEmailAsync(late, CancellationToken.None), found => found is null);
        await sweeper.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("1", "24")]
    [InlineData("2", "72")]
    [InlineData("0", "24")]
    [InlineData("400", "24")]
    public void The_age_limit_must_outlast_every_confirmation_link_and_stay_in_range(string days, string hours)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:PendingAccountDays"] = days })
            .Build();
        var flow = EmailFlowSettings.Default with { ConfirmationLifetime = TimeSpan.FromHours(int.Parse(hours, System.Globalization.CultureInfo.InvariantCulture)) };

        Should.Throw<InvalidOperationException>(() => AccountLifecycle.SweepSettings(configuration, flow));
    }

    [Fact]
    public void The_defaults_are_seven_days_every_hour_and_a_thirty_minute_reset_link()
    {
        var configuration = new ConfigurationBuilder().Build();

        AccountLifecycle.SweepSettings(configuration, EmailFlowSettings.Default).ShouldBe(new PendingSweepSettings(TimeSpan.FromDays(7), TimeSpan.FromHours(1)));
        AccountLifecycle.ResetSettings(configuration).Lifetime.ShouldBe(TimeSpan.FromMinutes(30));
    }
}
