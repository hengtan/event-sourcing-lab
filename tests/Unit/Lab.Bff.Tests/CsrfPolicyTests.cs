using Lab.Bff;

namespace Lab.Bff.Tests;

public sealed class CsrfPolicyTests
{
    private const string Allowed = "https://lab.example.com";

    private readonly CsrfPolicy _policy = new([Allowed, "http://localhost:5173/"]);

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("get")]
    public void Safe_methods_need_neither_the_header_nor_an_origin(string method)
    {
        _policy.Check(method, null, null, null).ShouldBe(CsrfVerdict.Allowed);
        _policy.Check(method, null, "https://evil.example", null).ShouldBe(CsrfVerdict.Allowed);
    }

    [Theory]
    [InlineData("POST", "1", Allowed, null, CsrfVerdict.Allowed)]
    [InlineData("PUT", "1", Allowed, null, CsrfVerdict.Allowed)]
    [InlineData("PATCH", "1", Allowed, null, CsrfVerdict.Allowed)]
    [InlineData("DELETE", "1", Allowed, null, CsrfVerdict.Allowed)]
    [InlineData("POST", "1", "http://localhost:5173", null, CsrfVerdict.Allowed)]
    [InlineData("POST", "1", "HTTPS://LAB.EXAMPLE.COM", null, CsrfVerdict.Allowed)]
    [InlineData("POST", null, Allowed, null, CsrfVerdict.MissingHeader)]
    [InlineData("POST", "", Allowed, null, CsrfVerdict.MissingHeader)]
    [InlineData("POST", "0", Allowed, null, CsrfVerdict.MissingHeader)]
    [InlineData("POST", "true", Allowed, null, CsrfVerdict.MissingHeader)]
    [InlineData("POST", "1", "https://evil.example", null, CsrfVerdict.ForeignOrigin)]
    [InlineData("POST", "1", "https://lab.example.com.evil.example", null, CsrfVerdict.ForeignOrigin)]
    [InlineData("POST", "1", "http://lab.example.com", null, CsrfVerdict.ForeignOrigin)]
    [InlineData("POST", "1", "null", null, CsrfVerdict.ForeignOrigin)]
    [InlineData("POST", "1", null, null, CsrfVerdict.ForeignOrigin)]
    [InlineData("POST", "1", "", null, CsrfVerdict.ForeignOrigin)]
    [InlineData("DELETE", null, "https://evil.example", null, CsrfVerdict.MissingHeader)]
    public void Unsafe_methods_need_the_header_and_an_allowed_origin(string method, string? header, string? origin, string? referer, CsrfVerdict expected)
    {
        _policy.Check(method, header, origin, referer).ShouldBe(expected);
    }

    [Theory]
    [InlineData("https://lab.example.com/console#/accounts", CsrfVerdict.Allowed)]
    [InlineData("https://evil.example/page", CsrfVerdict.ForeignOrigin)]
    [InlineData("https://lab.example.com.evil.example/", CsrfVerdict.ForeignOrigin)]
    [InlineData("not a url", CsrfVerdict.ForeignOrigin)]
    [InlineData("javascript:alert(1)", CsrfVerdict.ForeignOrigin)]
    public void Without_an_origin_the_referer_decides(string referer, CsrfVerdict expected)
    {
        _policy.Check("POST", "1", null, referer).ShouldBe(expected);
    }

    [Fact]
    public void A_present_origin_wins_over_a_friendly_referer()
    {
        _policy.Check("POST", "1", "https://evil.example", "https://lab.example.com/").ShouldBe(CsrfVerdict.ForeignOrigin);
    }
}
