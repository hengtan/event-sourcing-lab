using System.Net;
using System.Text.Json.Nodes;
using Lab.Gateway.Strangler;
using Lab.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using static Lab.Strangler.IntegrationTests.MigrationRig;

namespace Lab.Strangler.IntegrationTests;

public sealed class StranglerFigTests
{
    private const string Legacy = "legacy-monolith";
    private const string Modern = "movements";

    private static async Task SeedHistoryAsync(MigrationRig stack)
    {
        (await TransferAsync(stack.LegacyDirect, "acme", "seed-1", "42", "43", "125.50")).Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await TransferAsync(stack.LegacyDirect, "acme", "seed-2", "43", "42", "0.05")).Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await TransferAsync(stack.LegacyDirect, "globex", "seed-1", "7", "8", "49.99")).Response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    private static double Parity(MetricRecorder metrics, MigrationRig stack, string outcome) =>
        metrics.Of(StranglerMetrics.Parity, "seam", stack.Seam).Where(s => Equals(s.Tags["outcome"], outcome)).Sum(s => s.Value);

    private static double Routed(MetricRecorder metrics, MigrationRig stack, string target) =>
        metrics.Of(StranglerMetrics.Routed, "seam", stack.Seam).Where(s => Equals(s.Tags["target"], target)).Sum(s => s.Value);

    [Fact]
    public async Task Parity_holds_between_the_monolith_and_the_new_service_after_the_acl_import()
    {
        await using var stack = await StartAsync("Legacy");
        await SeedHistoryAsync(stack);
        await stack.ImportAsync("acme");
        await stack.ImportAsync("globex");

        var paths = new List<(string Tenant, string Path)>();
        foreach (var (tenant, account) in new[] { ("acme", "42"), ("acme", "43"), ("globex", "7"), ("globex", "8"), ("acme", "999"), ("globex", "42"), ("acme", "0042"), ("globex", "007"), ("acme", "00000000042") })
        {
            paths.Add((tenant, $"/accounts/{account}/statement"));
            paths.Add((tenant, $"/accounts/{account}/transfers"));
        }

        foreach (var (tenant, path) in paths)
        {
            var legacy = await GetAsync(stack.LegacyDirect, tenant, path);
            var modern = await GetAsync(stack.MovementsDirect, tenant, path);
            modern.Response.StatusCode.ShouldBe(legacy.Response.StatusCode, $"{tenant} {path}");
            JsonNode.DeepEquals(legacy.Body, modern.Body).ShouldBeTrue($"{tenant} {path}: legacy {legacy.Body?.ToJsonString()} new {modern.Body?.ToJsonString()}");
        }

        var padded = await TransferAsync(stack.MovementsDirect, "acme", "padded", "042", "43", "1.00");
        padded.Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        padded.Body!["from"]!.GetValue<string>().ShouldBe("42");
        var replay = await TransferAsync(stack.MovementsDirect, "acme", "padded", "42", "0043", "1.00");
        replay.Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        JsonNode.DeepEquals(replay.Body, padded.Body).ShouldBeTrue();
        var legacyReplay = await TransferAsync(stack.LegacyDirect, "acme", "padded", "0042", "43", "1.00");
        legacyReplay.Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        JsonNode.DeepEquals(legacyReplay.Body, padded.Body).ShouldBeTrue();
        (await TransferAsync(stack.MovementsDirect, "acme", "same-account", "042", "42", "1.00")).Response.StatusCode
            .ShouldBe((await TransferAsync(stack.LegacyDirect, "acme", "same-account", "042", "42", "1.00")).Response.StatusCode);

        var statement = (await GetAsync(stack.MovementsDirect, "acme", "/accounts/42/statement")).Body!;
        statement["balance"]!.GetValue<string>().ShouldBe("1373.55");
        statement["entries"]!.AsArray().Count.ShouldBe(4);
    }

    [Fact]
    public async Task Shadow_mode_answers_from_the_monolith_and_records_parity_for_every_read()
    {
        using var metrics = new MetricRecorder();
        await using var stack = await StartAsync("Shadow");
        await SeedHistoryAsync(stack);
        await stack.ImportAsync("acme");

        for (var i = 0; i < 10; i++)
        {
            var (response, body) = await GetAsync(stack.Client, "acme", i % 2 == 0 ? "/accounts/42/statement" : "/accounts/43/transfers");
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            ServedBy(response).ShouldBe(Legacy);
            body.ShouldNotBeNull();
        }

        await Eventually(() => Parity(metrics, stack, "match") == 10, "ten shadow comparisons");
        Parity(metrics, stack, "mismatch").ShouldBe(0);
        Routed(metrics, stack, "legacy").ShouldBe(10);
        Routed(metrics, stack, "modern").ShouldBe(0);
    }

    [Fact]
    public async Task Shadow_mode_never_mirrors_a_write_and_catches_the_new_service_falling_behind()
    {
        using var metrics = new MetricRecorder();
        await using var stack = await StartAsync("Shadow");
        await stack.ImportAsync("acme");

        var write = await TransferAsync(stack.Client, "acme", "shadow-write", "42", "43", "10.00");
        write.Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        ServedBy(write.Response).ShouldBe(Legacy);
        var modernHistory = await GetAsync(stack.MovementsDirect, "acme", "/accounts/42/transfers");
        modernHistory.Body!["transfers"]!.AsArray().ShouldBeEmpty();

        var stale = await GetAsync(stack.Client, "acme", "/accounts/42/statement");
        ServedBy(stale.Response).ShouldBe(Legacy);
        stale.Body!["balance"]!.GetValue<string>().ShouldBe("1490.00");
        await Eventually(() => Parity(metrics, stack, "mismatch") == 1, "the mismatch on the stale statement");

        await stack.ImportAsync("acme");
        await GetAsync(stack.Client, "acme", "/accounts/42/statement");
        await Eventually(() => Parity(metrics, stack, "match") == 1, "a match after the catch-up import");
        Parity(metrics, stack, "mismatch").ShouldBe(1);
    }

    [Fact]
    public async Task A_client_cannot_pick_the_side_with_the_internal_header()
    {
        await using var stack = await StartAsync("Legacy");
        await stack.ImportAsync("acme");

        ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42/statement", forcedTarget: "modern")).Response).ShouldBe(Legacy);
        ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42", forcedTarget: "modern")).Response).ShouldBe(Legacy, "a path outside every seam keeps its usual cluster");

        stack.Reconfigure("Stage", "Cutover");
        await Eventually(async () => ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42/statement")).Response) == Modern, "cutover applied");
        ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42/statement", forcedTarget: "legacy")).Response).ShouldBe(Modern);
    }

    [Fact]
    public async Task The_tenant_canary_moves_reads_and_writes_of_that_tenant_and_keeps_the_monolith_complete()
    {
        using var metrics = new MetricRecorder();
        await using var stack = await StartAsync("Canary", seam: new Dictionary<string, string?> { ["CanaryTenants:0"] = "acme" });
        await stack.ImportAsync("acme");
        await stack.ImportAsync("globex");

        ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42/statement")).Response).ShouldBe(Modern);
        ServedBy((await GetAsync(stack.Client, "globex", "/accounts/7/statement")).Response).ShouldBe(Legacy);

        var write = await TransferAsync(stack.Client, "acme", "canary-write", "42", "43", "300.00");
        write.Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        ServedBy(write.Response).ShouldBe(Modern);
        var again = await TransferAsync(stack.Client, "acme", "canary-write", "42", "43", "300.00");
        JsonNode.DeepEquals(again.Body, write.Body).ShouldBeTrue();

        var onLegacy = await GetAsync(stack.LegacyDirect, "acme", "/accounts/42/transfers");
        onLegacy.Body!["transfers"]!.AsArray().Single()!["id"]!.GetValue<string>().ShouldBe(write.Body!["id"]!.GetValue<string>());
        ServedBy((await TransferAsync(stack.Client, "globex", "globex-write", "7", "8", "1.00")).Response).ShouldBe(Legacy);

        var read = await GetAsync(stack.Client, "acme", "/accounts/42/statement");
        read.Body!["balance"]!.GetValue<string>().ShouldBe("1200.00");
        await Eventually(() => Parity(metrics, stack, "match") == 3, "the three shadowed reads, two of them reverse shadows");
        Parity(metrics, stack, "mismatch").ShouldBe(0);
    }

    [Fact]
    public async Task The_rollback_switch_sends_everything_back_without_a_restart_and_loses_no_write()
    {
        using var metrics = new MetricRecorder();
        await using var stack = await StartAsync("Cutover");
        await stack.ImportAsync("acme");

        var write = await TransferAsync(stack.Client, "acme", "before-rollback", "42", "43", "75.25");
        ServedBy(write.Response).ShouldBe(Modern);

        stack.Reconfigure("Rollback", "true");
        await Eventually(async () => ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42/statement")).Response) == Legacy, "rollback applied");
        var compared = metrics.Of(StranglerMetrics.Parity, "seam", stack.Seam).Count;

        var history = await GetAsync(stack.Client, "acme", "/accounts/42/transfers");
        ServedBy(history.Response).ShouldBe(Legacy);
        history.Body!["transfers"]!.AsArray().Select(t => t!["id"]!.GetValue<string>()).ShouldContain(write.Body!["id"]!.GetValue<string>());
        ServedBy((await TransferAsync(stack.Client, "acme", "during-rollback", "42", "43", "1.00")).Response).ShouldBe(Legacy);
        await Task.Delay(300);
        metrics.Of(StranglerMetrics.Parity, "seam", stack.Seam).Count.ShouldBe(compared, "a rolled back seam sends no shadow traffic to the new service");

        stack.Reconfigure("Rollback", "false");
        await stack.ImportAsync("acme");
        await Eventually(async () => ServedBy((await GetAsync(stack.Client, "acme", "/accounts/42/statement")).Response) == Modern, "roll forward applied");
    }

    [Fact]
    public async Task A_retired_seam_never_reaches_the_monolith_and_refuses_the_rollback_switch()
    {
        using var metrics = new MetricRecorder();
        await using var stack = await StartAsync("Retired", writeBack: false);
        await stack.ImportAsync("acme");
        await stack.StopLegacyAsync();

        var write = await TransferAsync(stack.Client, "acme", "after-retirement", "42", "43", "20.00");
        write.Response.StatusCode.ShouldBe(HttpStatusCode.Created);
        ServedBy(write.Response).ShouldBe(Modern);
        write.Body!["id"]!.GetValue<string>().ShouldBe("TR00000001");

        var rejectedBefore = metrics.Sum(StranglerMetrics.ConfigRejected);
        stack.Reconfigure("Rollback", "true");
        await Eventually(() => metrics.Sum(StranglerMetrics.ConfigRejected) > rejectedBefore, "the refused reload");

        stack.Reconfigure("Rollback", null);
        var rejectedAfterRollback = metrics.Sum(StranglerMetrics.ConfigRejected);
        stack.Reconfigure("Stage", "Cutover");
        await Eventually(() => metrics.Sum(StranglerMetrics.ConfigRejected) > rejectedAfterRollback, "the refused move back to cutover");

        var read = await GetAsync(stack.Client, "acme", "/accounts/42/statement");
        read.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        ServedBy(read.Response).ShouldBe(Modern);
        read.Body!["balance"]!.GetValue<string>().ShouldBe("1480.00");
        Routed(metrics, stack, "legacy").ShouldBe(0);
        metrics.Of(StranglerMetrics.Parity, "seam", stack.Seam).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_write_on_the_new_service_fails_closed_while_the_monolith_cannot_record_it()
    {
        await using var stack = await StartAsync("Cutover");
        await stack.ImportAsync("acme");
        await stack.StopLegacyAsync();

        var write = await TransferAsync(stack.Client, "acme", "legacy-down", "42", "43", "5.00");
        write.Response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        write.Body!["code"]!.GetValue<string>().ShouldBe("legacy_unavailable");
        var history = await GetAsync(stack.Client, "acme", "/accounts/42/transfers");
        ServedBy(history.Response).ShouldBe(Modern);
        history.Body!["transfers"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public void An_invalid_plan_stops_the_gateway_from_starting()
    {
        var config = GatewayConfig("broken", "Retired", "http://127.0.0.1:1", "http://127.0.0.1:2");
        config["Strangler:Seams:broken:Rollback"] = "true";
        Should.Throw<InvalidOperationException>(() => Lab.Gateway.GatewayHost.Build([], config)).Message.ShouldContain("retired");
    }

    [Fact]
    public async Task The_shipped_strangler_environment_routes_the_movements_seam_in_shadow_mode()
    {
        using var metrics = new MetricRecorder();
        await using var stack = await StartAsync("Legacy");
        await stack.ImportAsync("acme");
        var gateway = Lab.Gateway.GatewayHost.Build(["--environment", "Strangler"], new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["Shutdown:DrainSeconds"] = "0",
            ["ReverseProxy:Clusters:accounts:HealthCheck:Active:Enabled"] = "false",
            ["ReverseProxy:Clusters:legacy:Destinations:l1:Address"] = stack.LegacyDirect.BaseAddress!.ToString(),
            ["ReverseProxy:Clusters:modern:Destinations:m1:Address"] = stack.MovementsDirect.BaseAddress!.ToString(),
        });
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
            var (response, _) = await GetAsync(client, "acme", "/accounts/42/statement");
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            ServedBy(response).ShouldBe(Legacy);
            await Eventually(() => metrics.Of(StranglerMetrics.Parity, "seam", "movements").Any(s => Equals(s.Tags["outcome"], "match")), "shadow parity on the shipped seam");
        }
        finally
        {
            await gateway.StopAsync();
            await gateway.DisposeAsync();
        }
    }

    private static Task Eventually(Func<bool> condition, string what) => Eventually(() => Task.FromResult(condition()), what);

    private static async Task Eventually(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }

            await Task.Delay(25);
        }
    }
}
