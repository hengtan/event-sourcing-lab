using System.Net;

namespace Lab.Bff.IntegrationTests;

public sealed class CsrfTests
{
    private static readonly string[] Unsafe = ["POST", "PUT", "PATCH", "DELETE"];

    public static IEnumerable<object[]> Matrix()
    {
        foreach (var method in Unsafe)
        {
            foreach (var path in new[] { "/bff/session", "/api/accounts/accounts/abc/deposits" })
            {
                yield return [method, path, true, true, true];
                yield return [method, path, false, true, false];
                yield return [method, path, true, false, false];
                yield return [method, path, false, false, false];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Unsafe_methods_need_the_custom_header_and_an_allowed_origin(string method, string path, bool header, bool goodOrigin, bool allowed)
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        var before = upstream.Requests.Count;

        var response = await browser.SendAsync(method, path, new { email = "a@b.c", password = "a long enough password", amount = 1 }, csrf: header, origin: false, tweak: r =>
        {
            r.Headers.TryAddWithoutValidation("Origin", goodOrigin ? RunningBff.Origin : "https://evil.example");
        });

        if (allowed)
        {
            response.StatusCode.ShouldNotBe(HttpStatusCode.Forbidden);
        }
        else
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await response.ProblemTitleAsync()).ShouldBe("csrf.rejected");
            upstream.Requests.Count.ShouldBe(before);
        }
    }

    [Fact]
    public async Task A_forged_logout_does_not_end_the_session()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var forged = await browser.SendAsync("DELETE", "/bff/session", tweak: r => r.Headers.TryAddWithoutValidation("Origin", "https://evil.example"), origin: false);

        forged.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await browser.SendAsync("GET", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_missing_origin_falls_back_to_the_referer()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        var good = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new { amount = 1 }, r => r.Headers.TryAddWithoutValidation("Referer", "http://localhost:5173/#/accounts"), origin: false);
        var bad = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new { amount = 1 }, r => r.Headers.TryAddWithoutValidation("Referer", "https://evil.example/x"), origin: false);
        var neither = await browser.SendAsync("POST", "/api/accounts/accounts/abc/deposits", new { amount = 1 }, origin: false);

        good.StatusCode.ShouldBe(HttpStatusCode.OK);
        bad.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        neither.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Reads_need_neither_the_header_nor_the_origin()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();

        (await browser.SendAsync("GET", "/bff/session", csrf: false, origin: false)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await browser.SendAsync("GET", "/api/accounts/accounts/abc", csrf: false, origin: false)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Only_the_configured_origins_are_allowed()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["Bff:AllowedOrigins:0"] = "https://lab.example.com" });
        using var browser = bff.Browser();

        var dev = await browser.SendAsync("POST", "/bff/session", new { email = "a@b.c", password = "a long enough password" });
        var prod = await browser.SendAsync("POST", "/bff/session", new { email = "a@b.c", password = "a long enough password" }, r => { r.Headers.Remove("Origin"); r.Headers.Add("Origin", "https://lab.example.com"); }, origin: false);

        dev.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        prod.StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
