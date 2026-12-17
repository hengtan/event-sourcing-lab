using System.Diagnostics;
using System.Net;
using Lab.TestSupport;

namespace Lab.Bff.IntegrationTests;

public sealed class ProxyTests
{
    [Fact]
    public async Task Login_sets_an_httponly_strict_cookie_and_returns_a_profile_without_any_token()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        var response = await browser.LoginAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.TextAsync();
        foreach (var secret in upstream.IssuedAccessTokens.Concat(upstream.IssuedRefreshTokens))
        {
            body.ShouldNotContain(secret);
        }

        body.ToLowerInvariant().ShouldNotContain("token");
        body.ShouldContain("\"customerId\":\"22222222-2222-2222-2222-222222222222\"");
        body.ShouldContain("\"email\":\"ana@example.com\"");
        var cookie = browser.LastSetCookie!.ToLowerInvariant();
        cookie.ShouldStartWith("lab_session=");
        cookie.ShouldContain("httponly");
        cookie.ShouldContain("samesite=strict");
        cookie.ShouldContain("path=/");
        cookie.ShouldNotContain("domain");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        browser.SessionId!.ShouldNotContain("acc-");
    }

    [Fact]
    public async Task Over_https_settings_the_cookie_takes_the_host_prefix_and_secure()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["Bff:SecureCookies"] = "true" });
        using var browser = bff.Browser();

        await browser.LoginAsync();

        browser.LastSetCookie!.ShouldStartWith("__Host-lab_session=");
        browser.LastSetCookie.ToLowerInvariant().ShouldContain("secure");
    }

    [Fact]
    public async Task A_refused_login_is_relayed_with_its_status_and_retry_after_and_creates_no_session()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        var wrong = await browser.LoginAsync(password: "wrong");
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await wrong.ProblemTitleAsync()).ShouldBe("identity.invalid_credentials");
        wrong.Headers.Contains("Set-Cookie").ShouldBeFalse();

        var limited = await browser.LoginAsync(password: "limited");
        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(7));
        limited.Headers.Contains("Set-Cookie").ShouldBeFalse();
    }

    [Fact]
    public async Task The_client_ip_reaches_identity_so_its_per_address_limit_stays_meaningful()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        await browser.LoginAsync();

        upstream.To("POST", "/sessions").Single().Header("X-Forwarded-For").ShouldBe("127.0.0.1");
    }

    [Fact]
    public async Task A_proxied_call_carries_the_session_token_and_nothing_the_browser_must_not_control()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var token = upstream.IssuedAccessTokens.Single();
        using var span = Lab.SharedKernel.LabTelemetry.Source.StartActivity("test.browser");
        span.ShouldNotBeNull();

        var response = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits?x=1", new { amount = 5 }, request =>
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "9.9.9.9");
            request.Headers.TryAddWithoutValidation("X-HTTP-Method-Override", "DELETE");
            request.Headers.TryAddWithoutValidation("Idempotency-Key", "key-123");
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", "corr-1");
        });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var seen = upstream.To("POST", "/accounts/abc/deposits").Single();
        seen.Header("Authorization").ShouldBe($"Bearer {token}");
        seen.Header("Cookie").ShouldBeNull();
        seen.Header("Origin").ShouldBeNull();
        seen.Header("X-Lab-Csrf").ShouldBeNull();
        seen.Header("X-HTTP-Method-Override").ShouldBeNull();
        seen.Header("X-Forwarded-For").ShouldBe("127.0.0.1");
        seen.Header("Idempotency-Key").ShouldBe("key-123");
        seen.Header("X-Correlation-Id").ShouldBe("corr-1");
        seen.Header("traceparent")!.ShouldContain(span.TraceId.ToString());
        seen.Query.ShouldBe("?x=1");
        seen.Body.ShouldBe("{\"amount\":5}");
        response.Headers.GetValues("Idempotency-Replayed").Single().ShouldBe("true");
        response.Headers.Location!.OriginalString.ShouldBe("/api/accounts/accounts/abc/deposits/1");
    }

    [Fact]
    public async Task The_upstream_status_and_problem_document_come_back_untouched_and_unsafe_headers_do_not()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var response = await browser.SendAsync("GET", "/api/accounts/problem");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ProblemTitleAsync()).ShouldBe("account.insufficient_funds");
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        response.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(3));
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        response.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse();
        response.Headers.Contains("X-Powered-By").ShouldBeFalse();
    }

    [Fact]
    public async Task An_upstream_status_without_a_body_is_relayed_as_is_and_never_dressed_as_a_bff_problem()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var response = await browser.SendAsync("GET", "/api/accounts/bare-404");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        upstream.To("GET", "/bare-404").ShouldHaveSingleItem();
        (await response.Content.ReadAsStringAsync()).ShouldBeEmpty();
        response.Content.Headers.ContentType.ShouldBeNull();
    }

    [Fact]
    public async Task Unknown_services_and_the_identity_session_routes_are_404_and_never_reach_an_upstream()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var before = upstream.Requests.Count;

        foreach (var path in new[] { "/api/fakebank/x", "/api/nope/x", "/api/identity/sessions", "/api/identity/sessions/refresh", "/api/identity/sessions/current" })
        {
            var response = await browser.SendAsync(path.Contains("current") ? "DELETE" : "POST", path, new { refreshToken = "x" });
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
            (await response.ProblemTitleAsync()).ShouldBe("bff.unknown_route");
        }

        upstream.Requests.Count.ShouldBe(before);
    }

    [Theory]
    [InlineData("/api/accounts/%2e%2e/admin")]
    [InlineData("/api/accounts/a%2Fb")]
    [InlineData("/api/accounts/a%5Cb")]
    public async Task Encoded_traversal_in_the_path_never_reaches_an_upstream(string path)
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var before = upstream.Requests.Count;

        var response = await browser.SendAsync("GET", path);

        ((int)response.StatusCode).ShouldBeInRange(400, 404);
        upstream.Requests.Count.ShouldBe(before);
    }

    [Fact]
    public async Task Without_a_cookie_a_protected_route_is_session_required_and_no_upstream_is_called()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        var response = await browser.SendAsync("GET", "/api/accounts/accounts/abc");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await response.ProblemTitleAsync()).ShouldBe("session.required");
        upstream.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Registration_and_the_bank_list_work_without_a_session_and_carry_no_credentials()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        (await browser.SendAsync("POST", "/api/identity/customers", new { email = "a@b.c", password = "x" })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await browser.SendAsync("GET", "/api/identity/banks")).StatusCode.ShouldBe(HttpStatusCode.OK);

        upstream.Requests.ShouldAllBe(r => r.Header("Authorization") == null && r.Header("Cookie") == null);
    }

    [Fact]
    public async Task A_body_over_the_limit_is_413_before_anything_is_forwarded()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["Bff:MaxRequestBodyBytes"] = "2048" });
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var before = upstream.Requests.Count;

        var response = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new string('x', 5000).Insert(0, "\"") + "\"");

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        upstream.Requests.Count.ShouldBe(before);
    }

    [Fact]
    public async Task A_slow_upstream_is_a_504_and_an_unreachable_one_is_a_502()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["Bff:UpstreamTimeoutSeconds"] = "1", ["Bff:Upstreams:ledger"] = "http://127.0.0.1:1" });
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var slow = await browser.SendAsync("GET", "/api/accounts/slow");
        slow.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        (await slow.ProblemTitleAsync()).ShouldBe("bff.upstream_timeout");
        slow.Headers.Contains("Retry-After").ShouldBeTrue();

        var down = await browser.SendAsync("GET", "/api/ledger/anything");
        down.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await down.ProblemTitleAsync()).ShouldBe("bff.upstream_unreachable");
    }

    [Fact]
    public async Task The_browser_never_sees_a_cors_allowance()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        var preflight = await browser.SendAsync("OPTIONS", "/api/accounts/accounts/x", tweak: r =>
        {
            r.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            r.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "x-lab-csrf");
        });

        preflight.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse();
        preflight.Headers.Contains("Access-Control-Allow-Headers").ShouldBeFalse();
        var simple = await browser.SendAsync("GET", "/bff/session");
        simple.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse();
    }

    [Fact]
    public async Task A_server_sent_event_stream_flows_frame_by_frame_with_last_event_id_and_the_session_token()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        using var stream = await Sse.Open(browser, "/api/accounts/accounts/abc/stream", lastEventId: "5");
        (await stream.NextAsync()).Comment.ShouldBe("open");
        upstream.Emit("id: 6\nevent: balance\ndata: {\"balance\":100}\n\n");
        var first = Stopwatch.StartNew();
        var frame = await stream.NextEventAsync();
        first.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        frame.Id.ShouldBe("6");
        frame.Event.ShouldBe("balance");
        frame.Data.ShouldBe("{\"balance\":100}");
        upstream.Emit(": heartbeat\n\n");
        (await stream.NextAsync()).Comment.ShouldBe("heartbeat");
        upstream.Emit("id: 7\nevent: balance\ndata: {\"balance\":150}\n\n");
        (await stream.NextEventAsync()).Id.ShouldBe("7");

        stream.Response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");
        stream.Response.Content.Headers.ContentEncoding.ShouldBeEmpty();
        stream.Response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var seen = upstream.To("GET", "/accounts/abc/stream").Single();
        seen.Header("Last-Event-ID").ShouldBe("5");
        seen.Header("Authorization").ShouldBe($"Bearer {upstream.IssuedAccessTokens.Single()}");
        seen.Header("Cookie").ShouldBeNull();
        seen.Header("Accept").ShouldBe("text/event-stream");
    }

    [Fact]
    public async Task Closing_the_stream_in_the_browser_closes_it_upstream_so_the_per_customer_slot_is_released()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var stream = await Sse.Open(browser, "/api/accounts/accounts/abc/stream");
        (await stream.NextAsync()).Comment.ShouldBe("open");
        upstream.OpenStreams.ShouldBe(1);

        stream.Dispose();

        await upstream.StreamClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        upstream.OpenStreams.ShouldBe(0);
    }

    [Fact]
    public async Task When_the_upstream_ends_the_stream_the_browser_sees_the_end_frame_and_the_close()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        using var stream = await Sse.Open(browser, "/api/accounts/accounts/abc/stream");
        await stream.NextAsync();

        upstream.Emit("event: end\ndata: {\"reason\":\"token_expired\"}\n\n");
        upstream.EndStream();

        var end = await stream.NextEventAsync();
        end.Event.ShouldBe("end");
        end.Data.ShouldBe("{\"reason\":\"token_expired\"}");
        (await stream.EndedAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task Logs_never_contain_a_token_a_cookie_or_a_session_id()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        await browser.SendAsync("GET", "/api/accounts/accounts/abc");
        upstream.InvalidateAllAccessTokens();
        await browser.SendAsync("GET", "/api/accounts/accounts/abc");
        upstream.RejectRefresh = true;
        upstream.InvalidateAllAccessTokens();
        await browser.SendAsync("GET", "/api/accounts/accounts/abc");
        await browser.SendAsync("GET", "/api/ledger/x");

        bff.Logs.Lines.ShouldNotBeEmpty();
        var logs = string.Join('\n', bff.Logs.Lines);
        foreach (var secret in upstream.IssuedAccessTokens.Concat(upstream.IssuedRefreshTokens).Append(browser.SessionId!).Append("a long enough password"))
        {
            logs.ShouldNotContain(secret);
        }
    }
}
