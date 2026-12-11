using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Bff.IntegrationTests;

public sealed class SessionFlowTests
{
    [Fact]
    public async Task Who_am_i_answers_with_the_profile_and_never_a_token_and_401_without_a_cookie()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        var anonymous = await browser.SendAsync("GET", "/bff/session");
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.ProblemTitleAsync()).ShouldBe("session.required");

        await browser.LoginAsync();
        var me = await browser.SendAsync("GET", "/bff/session");

        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await me.TextAsync();
        body.ShouldContain("\"tenantId\":\"default\"");
        body.ShouldContain("\"roles\":[]");
        upstream.IssuedAccessTokens.ShouldAllBe(t => !body.Contains(t));
    }

    [Fact]
    public async Task Logging_in_again_with_a_cookie_issues_a_new_id_and_the_old_one_dies()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var first = browser.Cookie;

        await browser.LoginAsync();

        browser.Cookie.ShouldNotBe(first);
        (await browser.SendAsync("GET", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var old = bff.Browser();
        old.Cookie = first;
        var replay = await old.SendAsync("GET", "/bff/session");
        replay.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await replay.ProblemTitleAsync()).ShouldBe("session.expired");
        old.LastSetCookie!.ToLowerInvariant().ShouldContain("max-age=0");
    }

    [Fact]
    public async Task Logout_revokes_at_identity_clears_the_cookie_and_the_old_cookie_is_dead()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var stolen = browser.Cookie;
        var token = upstream.IssuedAccessTokens.Single();
        var refresh = upstream.IssuedRefreshTokens.Single();

        var logout = await browser.SendAsync("DELETE", "/bff/session");

        logout.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        browser.LastSetCookie!.ToLowerInvariant().ShouldContain("max-age=0");
        var revoke = upstream.To("DELETE", "/sessions/current").Single();
        revoke.Header("Authorization").ShouldBe($"Bearer {token}");
        revoke.Body.ShouldContain(refresh);

        using var thief = bff.Browser();
        thief.Cookie = stolen;
        (await thief.SendAsync("GET", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var proxied = await thief.SendAsync("GET", "/api/accounts/accounts/abc");
        proxied.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await proxied.ProblemTitleAsync()).ShouldBe("session.expired");
        (await thief.SendAsync("DELETE", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        upstream.To("GET", "/accounts/abc").Count().ShouldBe(0);
    }

    [Fact]
    public async Task Logging_out_without_a_session_is_still_204()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();

        (await browser.SendAsync("DELETE", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Confirming_two_factor_rotates_the_session_id()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var before = browser.Cookie;

        var confirm = await browser.SendAsync("POST", "/api/identity/me/totp/confirm", new { code = "123456" });

        confirm.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var after = browser.LastSetCookie!.Split(';')[0];
        after.ShouldNotBe(before);
        using var old = bff.Browser();
        old.Cookie = before;
        (await old.SendAsync("GET", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        browser.Cookie = after;
        (await browser.SendAsync("GET", "/api/accounts/accounts/abc")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_token_close_to_expiry_is_renewed_before_the_call_and_the_call_carries_the_new_token()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.AccessSeconds = 31;
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        upstream.AccessSeconds = 300;
        await Task.Delay(1500);

        var response = await browser.SendAsync("GET", "/api/accounts/accounts/abc");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        upstream.RefreshCalls.ShouldBe(1);
        var used = upstream.To("GET", "/accounts/abc").Single().Header("Authorization");
        used.ShouldBe($"Bearer {upstream.IssuedAccessTokens.Single(t => !t.StartsWith("acc-1-"))}");
        upstream.To("POST", "/sessions/refresh").Single().Body.ShouldContain(upstream.IssuedRefreshTokens.Single(t => t.StartsWith("ref-1-")));
    }

    [Fact]
    public async Task Thirty_concurrent_requests_on_an_expiring_token_cause_exactly_one_refresh()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.AccessSeconds = 31;
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        upstream.AccessSeconds = 300;
        await Task.Delay(1500);

        var responses = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => browser.SendAsync("GET", "/api/accounts/accounts/abc")));

        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.OK);
        upstream.RefreshCalls.ShouldBe(1);
        upstream.To("GET", "/accounts/abc").Select(r => r.Header("Authorization")).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task An_upstream_401_triggers_one_forced_refresh_and_one_retry()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        upstream.InvalidateAllAccessTokens();

        var response = await browser.SendAsync("GET", "/api/accounts/accounts/abc");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        upstream.RefreshCalls.ShouldBe(1);
        upstream.To("GET", "/accounts/abc").Count().ShouldBe(2);
        (await browser.SendAsync("GET", "/api/accounts/accounts/abc")).StatusCode.ShouldBe(HttpStatusCode.OK);
        upstream.RefreshCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_retried_write_replays_its_body_and_idempotency_key()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        upstream.InvalidateAllAccessTokens();

        var response = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new { amount = 9 }, r => r.Headers.TryAddWithoutValidation("Idempotency-Key", "k-1"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var calls = upstream.To("POST", "/accounts/abc/deposits").ToList();
        calls.Count.ShouldBe(2);
        calls.ShouldAllBe(c => c.Body == "{\"amount\":9}" && c.Header("Idempotency-Key") == "k-1");
    }

    [Fact]
    public async Task A_401_that_survives_the_retry_is_the_upstreams_own_answer_and_the_session_lives()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var response = await browser.SendAsync("GET", "/api/accounts/always-401");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await response.ProblemTitleAsync()).ShouldBe("upstream.says_no");
        upstream.To("GET", "/always-401").Count().ShouldBe(2);
        upstream.RefreshCalls.ShouldBe(1);
        (await browser.SendAsync("GET", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_rejected_refresh_ends_the_session_with_session_expired_and_clears_the_cookie()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        upstream.InvalidateAllAccessTokens();
        upstream.RejectRefresh = true;

        var response = await browser.SendAsync("GET", "/api/accounts/accounts/abc");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await response.ProblemTitleAsync()).ShouldBe("session.expired");
        browser.LastSetCookie!.ToLowerInvariant().ShouldContain("max-age=0");
        var next = await browser.SendAsync("GET", "/bff/session");
        next.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await next.ProblemTitleAsync()).ShouldBe("session.expired");
    }

    [Fact]
    public async Task A_replayed_refresh_token_is_reuse_and_the_console_session_ends()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var refresh = upstream.IssuedRefreshTokens.Single();
        using var direct = new HttpClient { BaseAddress = new Uri(upstream.Url) };
        (await direct.PostAsJsonAsync("/sessions/refresh", new { refreshToken = refresh })).StatusCode.ShouldBe(HttpStatusCode.OK);
        upstream.InvalidateAllAccessTokens();

        var response = await browser.SendAsync("GET", "/api/accounts/accounts/abc");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await response.ProblemTitleAsync()).ShouldBe("session.expired");
    }

    [Fact]
    public async Task With_the_session_store_down_every_route_is_503_and_no_upstream_is_ever_called()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, services: s => s.Replace(ServiceDescriptor.Singleton<ISessionStore>(new DownStore())));
        using var browser = bff.Browser();
        browser.Cookie = $"lab_session={SessionService.NewSessionId()}";

        foreach (var (method, path) in new[] { ("GET", "/bff/session"), ("DELETE", "/bff/session"), ("GET", "/api/accounts/accounts/abc"), ("POST", "/api/accounts/accounts/abc/deposits") })
        {
            var response = await browser.SendAsync(method, path, method == "POST" ? new { amount = 1 } : null);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, path);
            (await response.ProblemTitleAsync()).ShouldBe("bff.session_store_unavailable");
            response.Headers.Contains("Retry-After").ShouldBeTrue();
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        }

        upstream.To("GET", "/accounts/abc").ShouldBeEmpty();
        upstream.To("POST", "/accounts/abc/deposits").ShouldBeEmpty();
    }

    [Fact]
    public async Task With_the_store_down_a_login_is_503_gives_no_cookie_and_revokes_what_identity_just_issued()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, services: s => s.Replace(ServiceDescriptor.Singleton<ISessionStore>(new DownStore())));
        using var browser = bff.Browser();

        var response = await browser.LoginAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        upstream.To("DELETE", "/sessions/current").Count().ShouldBe(1);
    }

    [Fact]
    public async Task Public_routes_do_not_touch_the_store_so_registration_survives_a_store_outage()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, services: s => s.Replace(ServiceDescriptor.Singleton<ISessionStore>(new DownStore())));
        using var browser = bff.Browser();

        (await browser.SendAsync("GET", "/api/identity/banks")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await browser.SendAsync("GET", "/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_shared_limiter_throttles_the_bff_per_address_with_retry_after()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["RateLimit:Global:Permit"] = "5" });
        using var browser = bff.Browser();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++)
        {
            statuses.Add((await browser.SendAsync("GET", "/bff/session")).StatusCode);
        }

        statuses.Count(s => s == HttpStatusCode.TooManyRequests).ShouldBe(3);
        var limited = await browser.SendAsync("GET", "/bff/session");
        limited.Headers.Contains("Retry-After").ShouldBeTrue();
        (await limited.ProblemTitleAsync()).ShouldBe("rate_limited");
    }

    [Fact]
    public async Task Proxied_writes_draw_from_the_write_budget_and_reads_do_not()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["RateLimit:Write:Permit"] = "2" });
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var writes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            writes.Add((await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new { amount = 1 })).StatusCode);
        }

        writes.Count(s => s == HttpStatusCode.TooManyRequests).ShouldBeGreaterThanOrEqualTo(2);
        (await browser.SendAsync("GET", "/api/accounts/accounts/abc")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_write_bulkhead_sheds_a_second_concurrent_write_with_503_and_retry_after()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["Capacity:WriteConcurrency"] = "1", ["Capacity:QueueWaitMs"] = "0" });
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var held = browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits?hold=1", new { amount = 1 });
        await Task.Delay(500);
        var shed = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new { amount = 1 });
        upstream.HoldPost.SetResult();

        shed.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        shed.Headers.Contains("Retry-After").ShouldBeTrue();
        (await held).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
