using Lab.Web;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;

namespace Lab.BuildingBlocks.Tests;

public class FrontCorsTests
{
    private static async Task<IReadOnlyList<string>> AllowedOriginsAsync(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddLabWeb(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new HostingEnvironment { EnvironmentName = Environments.Production });
        var policy = await services.BuildServiceProvider().GetRequiredService<ICorsPolicyProvider>().GetPolicyAsync(new DefaultHttpContext(), "frontend");
        return policy!.Origins.ToList();
    }

    [Fact]
    public async Task A_service_with_no_cors_setting_still_accepts_the_front_dev_origin()
    {
        (await AllowedOriginsAsync([])).ShouldBe([LabWebExtensions.DefaultFrontOrigin]);
    }

    [Fact]
    public async Task A_configured_origin_replaces_the_default_instead_of_adding_to_it()
    {
        var allowed = await AllowedOriginsAsync(new() { ["Cors:Origins:0"] = "https://app.example.com" });

        allowed.ShouldBe(["https://app.example.com"]);
    }
}
