using Lab.Bff;

namespace Lab.Bff.Tests;

public sealed class ProxyRulesTests
{
    [Theory]
    [InlineData("identity")]
    [InlineData("accounts")]
    [InlineData("transfers")]
    [InlineData("ledger")]
    [InlineData("orders")]
    [InlineData("inventory")]
    [InlineData("payments")]
    [InlineData("invoices")]
    [InlineData("notifications")]
    [InlineData("antifraud")]
    public void Every_listed_service_is_reachable_and_needs_a_session(string service)
    {
        var decision = ProxyRules.Decide("GET", service, "accounts/abc");

        decision.Verdict.ShouldBe(RouteVerdict.Allowed);
        decision.Path.ShouldBe("/accounts/abc");
        decision.NeedsSession.ShouldBeTrue();
    }

    [Theory]
    [InlineData("fakebank")]
    [InlineData("agenttools")]
    [InlineData("alertsink")]
    [InlineData("localhost")]
    [InlineData("")]
    [InlineData("accounts.evil.example")]
    [InlineData("169.254.169.254")]
    public void Any_other_service_name_is_unknown(string service)
    {
        ProxyRules.Decide("GET", service, "x").Verdict.ShouldBe(RouteVerdict.UnknownService);
    }

    [Theory]
    [InlineData("sessions")]
    [InlineData("sessions/refresh")]
    [InlineData("sessions/current")]
    [InlineData("/sessions")]
    public void The_identity_session_routes_are_never_proxied_because_they_return_tokens(string path)
    {
        ProxyRules.Decide("POST", "identity", path).Verdict.ShouldBe(RouteVerdict.Blocked);
        ProxyRules.Decide("DELETE", "identity", path).Verdict.ShouldBe(RouteVerdict.Blocked);
        ProxyRules.Decide("GET", "IDENTITY", path).Verdict.ShouldBe(RouteVerdict.Blocked);
    }

    [Fact]
    public void Only_registration_and_the_bank_list_work_without_a_session()
    {
        ProxyRules.Decide("POST", "identity", "customers").NeedsSession.ShouldBeFalse();
        ProxyRules.Decide("GET", "identity", "banks").NeedsSession.ShouldBeFalse();
        ProxyRules.Decide("POST", "identity", "customers/confirm").NeedsSession.ShouldBeFalse();
        ProxyRules.Decide("POST", "identity", "customers/confirmation").NeedsSession.ShouldBeFalse();
        ProxyRules.Decide("GET", "identity", "customers/confirm").NeedsSession.ShouldBeTrue();
        ProxyRules.Decide("POST", "identity", "customers/other").NeedsSession.ShouldBeTrue();
        ProxyRules.Decide("GET", "identity", "customers").NeedsSession.ShouldBeTrue();
        ProxyRules.Decide("POST", "identity", "banks").NeedsSession.ShouldBeTrue();
        ProxyRules.Decide("GET", "identity", "me").NeedsSession.ShouldBeTrue();
        ProxyRules.Decide("GET", "identity", "tenants/uk/settings").NeedsSession.ShouldBeTrue();
        ProxyRules.Decide("GET", "accounts", "banks").NeedsSession.ShouldBeTrue();
    }

    [Theory]
    [InlineData("../admin")]
    [InlineData("accounts/../../x")]
    [InlineData("accounts/./x")]
    [InlineData("accounts//x")]
    [InlineData("accounts\\x")]
    [InlineData("accounts/%2e%2e/x")]
    [InlineData("accounts/%2F")]
    [InlineData("accounts/a b")]
    [InlineData("accounts/a\tb")]
    [InlineData("accounts/a\nb")]
    public void A_path_that_could_climb_out_of_the_service_is_refused(string path)
    {
        ProxyRules.Decide("GET", "accounts", path).Verdict.ShouldBe(RouteVerdict.BadPath);
    }

    [Fact]
    public void An_oversized_path_is_refused()
    {
        ProxyRules.Decide("GET", "accounts", new string('a', 3000)).Verdict.ShouldBe(RouteVerdict.BadPath);
    }

    [Theory]
    [InlineData("Authorization", false)]
    [InlineData("Cookie", false)]
    [InlineData("Set-Cookie", false)]
    [InlineData("Connection", false)]
    [InlineData("Keep-Alive", false)]
    [InlineData("Transfer-Encoding", false)]
    [InlineData("Upgrade", false)]
    [InlineData("Proxy-Authorization", false)]
    [InlineData("Host", false)]
    [InlineData("Origin", false)]
    [InlineData("Referer", false)]
    [InlineData("X-Forwarded-For", false)]
    [InlineData("X-Forwarded-Host", false)]
    [InlineData("X-HTTP-Method-Override", false)]
    [InlineData("X-Lab-Csrf", false)]
    [InlineData("X-Seed-Clock", false)]
    [InlineData("Accept-Encoding", false)]
    [InlineData("Idempotency-Key", true)]
    [InlineData("idempotency-key", true)]
    [InlineData("Queue-Token", true)]
    [InlineData("traceparent", true)]
    [InlineData("X-Correlation-Id", true)]
    [InlineData("Last-Event-ID", true)]
    [InlineData("Content-Type", true)]
    [InlineData("Accept", true)]
    [InlineData("X-Admin-Key", true)]
    public void Only_listed_request_headers_reach_the_upstream(string header, bool forwarded)
    {
        ProxyRules.IsForwardedRequestHeader(header).ShouldBe(forwarded);
    }

    [Theory]
    [InlineData("Set-Cookie", false)]
    [InlineData("Authorization", false)]
    [InlineData("WWW-Authenticate", false)]
    [InlineData("Connection", false)]
    [InlineData("Transfer-Encoding", false)]
    [InlineData("Access-Control-Allow-Origin", false)]
    [InlineData("Content-Type", true)]
    [InlineData("Retry-After", true)]
    [InlineData("Idempotency-Replayed", true)]
    public void Only_listed_response_headers_reach_the_browser(string header, bool returned)
    {
        ProxyRules.IsReturnedResponseHeader(header).ShouldBe(returned);
    }
}
