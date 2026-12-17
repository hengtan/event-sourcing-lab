using System.Net;
using Lab.TestSupport;
using Lab.Web;

namespace Lab.Bff.IntegrationTests;

public sealed class SharedRateLimitTests
{
    private static string NewAddress() => $"2001:db8:{Random.Shared.Next(0x10000):x4}:{Random.Shared.Next(0x10000):x4}::1";

    private static Dictionary<string, string?> Shared(string redis, int replicas = 1) => new()
    {
        ["RateLimit:Global:Permit"] = "6",
        ["RateLimit:Global:WindowSeconds"] = "3600",
        ["RateLimit:Distributed:Enabled"] = "true",
        ["RateLimit:Distributed:Redis"] = redis,
        ["RateLimit:Distributed:Replicas"] = replicas.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Proxy:TrustedProxies:0"] = "127.0.0.1",
    };

    private static async Task<List<HttpResponseMessage>> RoundRobinAsync(RunningBff[] bffs, string address, int attempts)
    {
        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < attempts; i++)
        {
            using var browser = bffs[i % bffs.Length].Browser();
            responses.Add(await browser.SendAsync("GET", "/bff/session", tweak: r => r.Headers.TryAddWithoutValidation("X-Forwarded-For", address)));
        }

        return responses;
    }

    private static async Task<RunningBff[]> StartThreeAsync(FakeUpstream upstream, Dictionary<string, string?> config) =>
    [
        await RunningBff.StartAsync(upstream, config),
        await RunningBff.StartAsync(upstream, config),
        await RunningBff.StartAsync(upstream, config),
    ];

    [RequiresInfraFact(6379)]
    public async Task Three_bff_instances_sharing_one_redis_hold_a_caller_to_one_limit_and_say_so_in_the_ratelimit_fields()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        var bffs = await StartThreeAsync(upstream, Shared(RequiresInfraFactAttribute.RedisConnection));
        try
        {
            var responses = await RoundRobinAsync(bffs, NewAddress(), 18);

            responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).ShouldBe(12);
            responses[0].StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            responses[0].Headers.GetValues(RateLimitHeaders.PolicyHeader).Single().ShouldBe("\"all\";q=6;w=3600");
            responses[0].Headers.GetValues(RateLimitHeaders.StateHeader).Single().ShouldBe("\"all\";r=5;t=600");
            responses[5].Headers.GetValues(RateLimitHeaders.StateHeader).Single().ShouldStartWith("\"all\";r=0;");
            responses[^1].Headers.GetValues(RateLimitHeaders.StateHeader).Single().ShouldStartWith("\"all\";r=0;");
        }
        finally
        {
            foreach (var bff in bffs)
            {
                await bff.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task With_redis_down_three_bff_instances_each_take_a_third_so_together_they_still_admit_the_limit()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        var bffs = await StartThreeAsync(upstream, Shared("localhost:1", replicas: 3));
        try
        {
            var responses = await RoundRobinAsync(bffs, NewAddress(), 18);

            responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).ShouldBe(12);
            responses.ShouldAllBe(r => !r.Headers.Contains(RateLimitHeaders.PolicyHeader));
        }
        finally
        {
            foreach (var bff in bffs)
            {
                await bff.DisposeAsync();
            }
        }
    }
}
