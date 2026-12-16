using Lab.Auth;
using Lab.Bff;
using Lab.Bff.Host;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lab.Bff.Tests;

public sealed class CookieAndSettingsTests
{
    private static BffSettings Settings(bool secure) =>
        new(BffSettings.DefaultIdleTimeout, BffSettings.DefaultAbsoluteLifetime, BffSettings.DefaultRefreshLead, secure, ["http://localhost:5173"], BffSettings.DefaultMaxRequestBodyBytes, TimeSpan.FromSeconds(30));

    private static string SetCookie(Action<SessionCookie, HttpContext> act, bool secure)
    {
        var context = new DefaultHttpContext();
        act(new SessionCookie(Settings(secure)), context);
        return context.Response.Headers.SetCookie.ToString();
    }

    [Fact]
    public void Over_https_the_cookie_carries_the_host_prefix_and_every_protective_attribute()
    {
        var header = SetCookie((c, h) => c.Issue(h, "abc"), secure: true);

        header.ShouldStartWith("__Host-lab_session=abc");
        header.ToLowerInvariant().ShouldContain("secure");
        header.ToLowerInvariant().ShouldContain("httponly");
        header.ToLowerInvariant().ShouldContain("samesite=strict");
        header.ShouldContain("path=/");
        header.ToLowerInvariant().ShouldNotContain("domain");
        header.ToLowerInvariant().ShouldNotContain("expires");
        header.ToLowerInvariant().ShouldNotContain("max-age");
    }

    [Fact]
    public void On_plain_http_for_local_development_the_prefix_and_secure_are_dropped_but_the_rest_stays()
    {
        var header = SetCookie((c, h) => c.Issue(h, "abc"), secure: false);

        header.ShouldStartWith("lab_session=abc");
        header.ToLowerInvariant().ShouldNotContain("secure");
        header.ToLowerInvariant().ShouldContain("httponly");
        header.ToLowerInvariant().ShouldContain("samesite=strict");
        header.ToLowerInvariant().ShouldNotContain("domain");
    }

    [Fact]
    public void Clearing_expires_the_cookie_with_the_same_attributes()
    {
        var header = SetCookie((c, h) => c.Clear(h), secure: true);

        header.ShouldStartWith("__Host-lab_session=;");
        header.ToLowerInvariant().ShouldContain("max-age=0");
        header.ToLowerInvariant().ShouldContain("secure");
        header.ToLowerInvariant().ShouldContain("httponly");
        header.ToLowerInvariant().ShouldContain("samesite=strict");
    }

    [Fact]
    public void The_cookie_is_read_back_by_its_configured_name()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = "other=1; __Host-lab_session=value-1";

        new SessionCookie(Settings(true)).Read(context).ShouldBe("value-1");
        new SessionCookie(Settings(false)).Read(context).ShouldBeNull();
    }

    [Fact]
    public void Defaults_are_the_documented_ones_and_cookies_are_secure_unless_switched_off()
    {
        var settings = BffHost.SettingsFrom(new ConfigurationBuilder().Build());

        settings.IdleTimeout.ShouldBe(TimeSpan.FromMinutes(15));
        settings.AbsoluteLifetime.ShouldBe(TimeSpan.FromHours(8));
        settings.RefreshLead.ShouldBe(TimeSpan.FromSeconds(30));
        settings.SecureCookies.ShouldBeTrue();
        settings.AllowedOrigins.ShouldBe(["http://localhost:5173"]);
        settings.CookieName.ShouldBe("__Host-lab_session");
    }

    [Theory]
    [InlineData("Bff:IdleMinutes", "0")]
    [InlineData("Bff:IdleMinutes", "2000")]
    [InlineData("Bff:AbsoluteHours", "0")]
    [InlineData("Bff:AbsoluteHours", "9999")]
    [InlineData("Bff:RefreshLeadSeconds", "0")]
    [InlineData("Bff:MaxRequestBodyBytes", "10")]
    public void Out_of_range_settings_stop_the_service_from_starting(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        Should.Throw<InvalidOperationException>(() => BffHost.SettingsFrom(configuration)).Message.ShouldContain(key);
    }

    [Fact]
    public void The_service_refuses_to_start_without_a_session_key()
    {
        Should.Throw<InvalidOperationException>(() => BffHost.Build([], new Lab.Web.HostOverrides(Config: new Dictionary<string, string?>()))).Message.ShouldContain("Bff:SessionKey");
        Should.Throw<InvalidOperationException>(() => BffHost.Build([], new Lab.Web.HostOverrides(Config: new Dictionary<string, string?> { ["Bff:SessionKey"] = "too short" }))).Message.ShouldContain("Bff:SessionKey");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Production")]
    public async Task The_service_holds_no_signing_key_and_still_refuses_whatever_is_not_one_of_its_anonymous_routes(string? environment)
    {
        var config = new Dictionary<string, string?> { ["Bff:SessionKey"] = new string('s', 48) };
        if (environment is not null)
        {
            config["ASPNETCORE_ENVIRONMENT"] = environment;
        }

        await using var app = BffHost.Build([], new Lab.Web.HostOverrides(Config: config));

        var options = app.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        options.FallbackPolicy.ShouldNotBeNull();
        options.FallbackPolicy.Requirements.OfType<DenyAnonymousAuthorizationRequirement>().ShouldNotBeEmpty();
        foreach (var name in new[] { LabPolicies.Authenticated, LabPolicies.Staff, LabPolicies.TenantAdmin })
        {
            options.GetPolicy(name).ShouldNotBeNull().Requirements.OfType<DenyAnonymousAuthorizationRequirement>().ShouldNotBeEmpty(name);
        }
    }

    [Fact]
    public void An_upstream_url_with_credentials_or_the_wrong_scheme_is_refused()
    {
        foreach (var bad in new[] { "ftp://x", "http://user:pw@host", "not a url", "http://host/path?x=1" })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Bff:Upstreams:accounts"] = bad }).Build();
            Should.Throw<InvalidOperationException>(() => new UpstreamMap(configuration));
        }
    }
}
