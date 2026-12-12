using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Identity.Contracts;

namespace Lab.Identity.IntegrationTests;

public sealed class RateLimitTests
{
    private static Dictionary<string, string?> Tight(int login = 3, int register = 3, int seconds = 60, int global = 100000) => new()
    {
        ["RateLimit:Login:Permit"] = login.ToString(),
        ["RateLimit:Login:WindowSeconds"] = seconds.ToString(),
        ["RateLimit:Register:Permit"] = register.ToString(),
        ["RateLimit:Register:WindowSeconds"] = seconds.ToString(),
        ["RateLimit:Global:Permit"] = global.ToString(),
        ["RateLimit:Global:WindowSeconds"] = "60",
    };

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    [Fact]
    public async Task Login_returns_429_with_retry_after_and_a_problem_body_after_the_limit()
    {
        using var factory = Harness.IdentityFactory(Tight(login: 3));
        using var client = factory.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            (await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.10")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var limited = await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.10");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 60);
        limited.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var body = await limited.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe("rate_limited");
        body.GetProperty("status").GetInt32().ShouldBe(429);
    }

    [Fact]
    public async Task Registration_has_its_own_limit_that_does_not_use_up_the_login_budget()
    {
        using var factory = Harness.IdentityFactory(Tight(login: 3, register: 2));
        using var client = factory.CreateClient();

        (await Harness.RegisterAsync(client, NewEmail(), ip: "203.0.113.20")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Harness.RegisterAsync(client, NewEmail(), ip: "203.0.113.20")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var limited = await Harness.RegisterAsync(client, NewEmail(), ip: "203.0.113.20");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.Contains("Retry-After").ShouldBeTrue();
        (await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.20")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_window_resets_and_the_caller_can_try_again()
    {
        using var factory = Harness.IdentityFactory(Tight(login: 1, seconds: 3));
        using var client = factory.CreateClient();

        (await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.30")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var limited = await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.30");
        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        await Task.Delay(TimeSpan.FromMilliseconds(3500));

        (await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.30")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Different_addresses_have_independent_budgets()
    {
        using var factory = Harness.IdentityFactory(Tight(login: 2));
        using var client = factory.CreateClient();

        await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.41");
        await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.41");

        (await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.41")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await Harness.LoginRawAsync(client, NewEmail(), ip: "203.0.113.42")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.LoginRawAsync(client, NewEmail(), ip: "2001:db8::1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_global_per_address_limit_covers_every_route()
    {
        using var factory = Harness.IdentityFactory(Tight(global: 5));
        using var client = factory.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            using var ok = new HttpRequestMessage(HttpMethod.Get, "/banks");
            Harness.WithIp(ok, "203.0.113.50");
            (await client.SendAsync(ok)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var limited = new HttpRequestMessage(HttpMethod.Get, "/banks");
        Harness.WithIp(limited, "203.0.113.50");
        var response = await client.SendAsync(limited);
        using var other = new HttpRequestMessage(HttpMethod.Get, "/banks");
        Harness.WithIp(other, "203.0.113.51");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.Contains("Retry-After").ShouldBeTrue();
        (await client.SendAsync(other)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_health_check_is_never_throttled()
    {
        using var factory = Harness.IdentityFactory(Tight(global: 1));
        using var client = factory.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
            Harness.WithIp(request, "203.0.113.60");
            (await client.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task X_forwarded_for_from_an_untrusted_caller_cannot_dodge_or_frame_another_address()
    {
        using var factory = Harness.IdentityFactory(Tight(login: 2));
        using var client = factory.CreateClient();

        async Task<HttpStatusCode> Attempt(string spoofed)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/sessions") { Content = JsonContent.Create(new LoginRequest(NewEmail(), Harness.Password)) };
            Harness.WithIp(request, "198.51.100.7");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", spoofed);
            return (await client.SendAsync(request)).StatusCode;
        }

        (await Attempt("1.1.1.1")).ShouldBe(HttpStatusCode.Unauthorized);
        (await Attempt("2.2.2.2")).ShouldBe(HttpStatusCode.Unauthorized);
        (await Attempt("3.3.3.3")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task X_forwarded_for_is_honored_only_from_a_configured_trusted_proxy()
    {
        var config = Tight(login: 2);
        config["Proxy:TrustedProxies:0"] = "10.0.0.1";
        using var factory = Harness.IdentityFactory(config);
        using var client = factory.CreateClient();

        async Task<HttpStatusCode> ViaProxy(string proxy, string clientAddress)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/sessions") { Content = JsonContent.Create(new LoginRequest(NewEmail(), Harness.Password)) };
            Harness.WithIp(request, proxy);
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", clientAddress);
            return (await client.SendAsync(request)).StatusCode;
        }

        (await ViaProxy("10.0.0.1", "203.0.113.70")).ShouldBe(HttpStatusCode.Unauthorized);
        (await ViaProxy("10.0.0.1", "203.0.113.70")).ShouldBe(HttpStatusCode.Unauthorized);
        (await ViaProxy("10.0.0.1", "203.0.113.70")).ShouldBe(HttpStatusCode.TooManyRequests);
        (await ViaProxy("10.0.0.1", "203.0.113.71")).ShouldBe(HttpStatusCode.Unauthorized);
        (await ViaProxy("10.0.0.2", "203.0.113.72")).ShouldBe(HttpStatusCode.Unauthorized);
        (await ViaProxy("10.0.0.2", "203.0.113.73")).ShouldBe(HttpStatusCode.Unauthorized);
        (await ViaProxy("10.0.0.2", "203.0.113.74")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_trusted_proxy_chain_is_read_from_the_right_and_a_spoofed_left_entry_is_ignored()
    {
        var config = Tight(login: 1);
        config["Proxy:TrustedNetworks:0"] = "10.0.0.0/8";
        using var factory = Harness.IdentityFactory(config);
        using var client = factory.CreateClient();

        async Task<HttpStatusCode> Attempt(string forwarded)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/sessions") { Content = JsonContent.Create(new LoginRequest(NewEmail(), Harness.Password)) };
            Harness.WithIp(request, "10.1.2.3");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwarded);
            return (await client.SendAsync(request)).StatusCode;
        }

        (await Attempt("9.9.9.9, 203.0.113.80")).ShouldBe(HttpStatusCode.Unauthorized);
        (await Attempt("8.8.8.8, 203.0.113.80")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_bad_limit_configuration_stops_the_service_from_starting()
    {
        using var factory = Harness.IdentityFactory(new() { ["RateLimit:Login:Permit"] = "0" });

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var client = factory.CreateClient();
            await client.GetAsync("/health");
        });
    }
}

public sealed class LoginIndistinguishabilityTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static async Task<(HttpStatusCode Status, string Title, string? Detail, string? Type)> Shape(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.GetProperty("title").GetString()!, body.TryGetProperty("detail", out var d) ? d.GetString() : null, body.TryGetProperty("type", out var t) ? t.GetString() : null);
    }

    [Fact]
    public async Task An_unknown_email_and_a_wrong_password_give_the_same_status_and_body()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var known = NewEmail();
        await Harness.RegisterConfirmedAsync(client, known);

        var unknown = await Shape(await Harness.LoginRawAsync(client, NewEmail()));
        var wrong = await Shape(await Harness.LoginRawAsync(client, known, "this is the wrong password"));

        unknown.ShouldBe(wrong);
        unknown.Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unknown_email_and_a_pending_account_cost_about_as_much_as_a_wrong_password()
    {
        const int warmUp = 6;
        const int rounds = 25;
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var known = new List<string>();
        var pending = new List<string>();
        for (var i = 0; i < warmUp + rounds; i++)
        {
            var confirmed = NewEmail();
            await Harness.RegisterConfirmedAsync(client, confirmed);
            known.Add(confirmed);
            var unconfirmed = NewEmail();
            (await Harness.RegisterAsync(client, unconfirmed)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            pending.Add(unconfirmed);
        }

        var attempts = new Func<int, Task>[]
        {
            i => Harness.LoginRawAsync(client, NewEmail()),
            i => Harness.LoginRawAsync(client, known[i], "x"),
            i => Harness.LoginRawAsync(client, pending[i], "x"),
        };
        var series = new List<double>[] { [], [], [] };

        for (var i = 0; i < warmUp + rounds; i++)
        {
            for (var k = 0; k < attempts.Length; k++)
            {
                var which = (k + i) % attempts.Length;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                await attempts[which](i);
                if (i >= warmUp)
                {
                    series[which].Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
        }

        static double Median(List<double> values)
        {
            var ordered = values.Order().ToList();
            return ordered[ordered.Count / 2];
        }

        var unknown = Median(series[0]);
        var wrong = Median(series[1]);
        var unconfirmedPath = Median(series[2]);

        (unknown / wrong).ShouldBeInRange(0.7, 1.4);
        (unconfirmedPath / wrong).ShouldBeInRange(0.7, 1.4);
    }

    [Fact]
    public async Task Locking_an_unknown_email_looks_exactly_like_locking_a_real_one_over_http()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var known = NewEmail();
        var ghost = NewEmail();
        await Harness.RegisterConfirmedAsync(client, known);

        var knownShapes = new List<(HttpStatusCode, string, string?, string?)>();
        var ghostShapes = new List<(HttpStatusCode, string, string?, string?)>();
        for (var i = 0; i < 7; i++)
        {
            knownShapes.Add(await Shape(await Harness.LoginRawAsync(client, known, "wrong password again")));
            ghostShapes.Add(await Shape(await Harness.LoginRawAsync(client, ghost, "wrong password again")));
        }

        ghostShapes.ShouldBe(knownShapes);
        knownShapes[^1].Item1.ShouldBe(HttpStatusCode.TooManyRequests);
        knownShapes[0].Item1.ShouldBe(HttpStatusCode.Unauthorized);
    }
}

public sealed class RegistrationEmailHttpTests
{
    [Theory]
    [InlineData("<img/src=x/onerror=alert(1)>@example.com")]
    [InlineData("\"quoted\"@example.com")]
    [InlineData("white space@example.com")]
    [InlineData("tab\t@example.com")]
    [InlineData("ana@exa<mple.com")]
    public async Task A_malicious_email_is_a_422_problem_and_no_account_is_created(string email)
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();

        var response = await Harness.RegisterAsync(client, email);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe("identity.invalid_email");
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_valid_email_registers_and_a_case_variant_gets_the_very_same_answer_without_touching_the_account()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = $"Ana.{Guid.NewGuid():N}@Example.com";

        var fresh = await Harness.RegisterAsync(client, email);
        await Harness.ConfirmAsync(client, email);
        var repeated = await Harness.RegisterAsync(client, email.ToUpperInvariant(), password: "another password, longer than twelve");

        fresh.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        repeated.StatusCode.ShouldBe(fresh.StatusCode);
        (await repeated.Content.ReadAsStringAsync()).ShouldBe(await fresh.Content.ReadAsStringAsync());
        repeated.Headers.Location.ShouldBe(fresh.Headers.Location);
        repeated.Content.Headers.ContentType.ShouldBe(fresh.Content.Headers.ContentType);
        (await Harness.LoginRawAsync(client, email.ToLowerInvariant())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Harness.LoginRawAsync(client, email.ToLowerInvariant(), "another password, longer than twelve")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
