namespace Lab.Bff.IntegrationTests;

public sealed class DebugTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Dump()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream);
        using var browser = bff.Browser();
        await browser.LoginAsync();
        await browser.SendAsync("GET", "/api/accounts/accounts/abc", tweak: r => r.Headers.TryAddWithoutValidation("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"));
        var p = await bff.Browser().SendAsync("GET", "/bff/session", tweak: r => r.Headers.TryAddWithoutValidation("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"));
        output.WriteLine("PROBLEM " + await p.TextAsync());
        foreach (var r in upstream.Requests)
        {
            output.WriteLine(r.Method + " " + r.Path + " " + string.Join(";", r.Headers.Select(h => h.Key + "=" + h.Value)));
        }
    }
}
