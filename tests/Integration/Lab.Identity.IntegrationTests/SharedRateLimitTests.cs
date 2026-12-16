using System.Net;
using Lab.TestSupport;
using Lab.Web;

namespace Lab.Identity.IntegrationTests;

public sealed class SharedRateLimitTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static string NewAddress() => $"2001:db8:{Random.Shared.Next(0x10000):x4}:{Random.Shared.Next(0x10000):x4}::1";

    private static Dictionary<string, string?> Shared(string redis, int replicas = 1) => new()
    {
        ["RateLimit:Login:Permit"] = "6",
        ["RateLimit:Login:WindowSeconds"] = "3600",
        ["RateLimit:Register:Permit"] = "6",
        ["RateLimit:Register:WindowSeconds"] = "3600",
        ["RateLimit:Distributed:Enabled"] = "true",
        ["RateLimit:Distributed:Redis"] = redis,
        ["RateLimit:Distributed:Replicas"] = replicas.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static async Task<List<HttpResponseMessage>> LoginRoundRobinAsync(HttpClient[] clients, string address, int attempts)
    {
        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < attempts; i++)
        {
            responses.Add(await Harness.LoginRawAsync(clients[i % clients.Length], NewEmail(), ip: address));
        }

        return responses;
    }

    [RequiresInfraFact(6379)]
    public async Task Three_instances_sharing_one_redis_hold_an_address_to_one_login_limit_not_three()
    {
        var config = Shared(RequiresInfraFactAttribute.RedisConnection);
        using var first = Harness.IdentityFactory(config);
        using var second = Harness.IdentityFactory(config);
        using var third = Harness.IdentityFactory(config);
        HttpClient[] clients = [first.CreateClient(), second.CreateClient(), third.CreateClient()];
        var address = NewAddress();

        var responses = await LoginRoundRobinAsync(clients, address, 18);

        responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized).ShouldBe(6);
        responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).ShouldBe(12);
        responses[0].Headers.GetValues(RateLimitHeaders.PolicyHeader).Single().ShouldStartWith("\"identity-login\";q=6;w=3600, \"all\";q=100000;w=60");
        responses[0].Headers.GetValues(RateLimitHeaders.StateHeader).Single().ShouldStartWith("\"identity-login\";r=5;t=600, \"all\";r=99999;t=1");
        var refused = responses[^1];
        refused.Headers.GetValues(RateLimitHeaders.StateHeader).Single().ShouldStartWith("\"identity-login\";r=0;");
        refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 600);
        (await Harness.LoginRawAsync(clients[1], NewEmail(), ip: NewAddress())).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.RegisterAsync(clients[2], NewEmail(), ip: address)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        foreach (var client in clients)
        {
            client.Dispose();
        }
    }

    [Fact]
    public async Task With_redis_down_three_instances_each_hold_an_address_to_a_third_so_together_they_still_admit_the_limit()
    {
        var config = Shared("localhost:1", replicas: 3);
        using var first = Harness.IdentityFactory(config);
        using var second = Harness.IdentityFactory(config);
        using var third = Harness.IdentityFactory(config);
        HttpClient[] clients = [first.CreateClient(), second.CreateClient(), third.CreateClient()];

        var responses = await LoginRoundRobinAsync(clients, NewAddress(), 18);

        responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized).ShouldBe(6);
        responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).ShouldBe(12);
        responses.ShouldAllBe(r => !r.Headers.Contains(RateLimitHeaders.PolicyHeader));
        foreach (var client in clients)
        {
            client.Dispose();
        }
    }
}
