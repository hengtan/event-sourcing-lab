using Lab.Gateway.Strangler;

namespace Lab.Gateway.Tests;

public sealed class StranglerRouterTests
{
    private static SeamPlan Seam(MigrationStage stage, int percent = 0, bool rollback = false, params string[] tenants)
    {
        var options = new StranglerOptions();
        var seam = new SeamOptions { Stage = stage, CanaryPercent = percent, Rollback = rollback };
        seam.Routes.Add("GET /accounts/{id}/statement");
        foreach (var tenant in tenants)
        {
            seam.CanaryTenants.Add(tenant);
        }

        options.Seams["movements"] = seam;
        var plan = StranglerPlan.Compile(options, out var errors);
        errors.ShouldBeEmpty();
        return plan.Seams.Single();
    }

    [Theory]
    [InlineData(MigrationStage.Legacy, true, Target.Legacy, false)]
    [InlineData(MigrationStage.Shadow, true, Target.Legacy, true)]
    [InlineData(MigrationStage.Shadow, false, Target.Legacy, false)]
    [InlineData(MigrationStage.Cutover, true, Target.Modern, true)]
    [InlineData(MigrationStage.Cutover, false, Target.Modern, false)]
    [InlineData(MigrationStage.Retired, true, Target.Modern, false)]
    public void Each_stage_picks_a_primary_and_shadows_only_safe_methods(MigrationStage stage, bool safe, Target primary, bool shadow)
    {
        StranglerRouter.Decide(Seam(stage), "acme", safe).ShouldBe(new Decision(primary, shadow));
    }

    [Theory]
    [InlineData(MigrationStage.Shadow)]
    [InlineData(MigrationStage.Canary)]
    [InlineData(MigrationStage.Cutover)]
    public void Rollback_sends_everything_to_legacy_and_stops_touching_the_new_service(MigrationStage stage)
    {
        var seam = Seam(stage, percent: 100, rollback: true, "acme");
        StranglerRouter.Decide(seam, "acme", safeMethod: true).ShouldBe(new Decision(Target.Legacy, false));
        StranglerRouter.Decide(seam, "acme", safeMethod: false).ShouldBe(new Decision(Target.Legacy, false));
    }

    [Fact]
    public void Canary_by_tenant_list_moves_only_the_listed_tenants()
    {
        var seam = Seam(MigrationStage.Canary, 0, false, "acme");
        StranglerRouter.Decide(seam, "acme", true).Primary.ShouldBe(Target.Modern);
        StranglerRouter.Decide(seam, "acme", false).Primary.ShouldBe(Target.Modern);
        StranglerRouter.Decide(seam, "globex", true).Primary.ShouldBe(Target.Legacy);
        StranglerRouter.Decide(seam, "globex", false).Primary.ShouldBe(Target.Legacy);
    }

    [Fact]
    public void A_request_without_a_tenant_stays_on_legacy_during_the_canary()
    {
        StranglerRouter.Decide(Seam(MigrationStage.Canary, 100), null, true).Primary.ShouldBe(Target.Legacy);
        StranglerRouter.Decide(Seam(MigrationStage.Canary, 100), "", true).Primary.ShouldBe(Target.Legacy);
    }

    [Fact]
    public void The_percentage_canary_is_sticky_per_tenant_and_grows_monotonically()
    {
        var tenants = Enumerable.Range(0, 2000).Select(i => $"tenant-{i}").ToArray();
        var previous = new HashSet<string>();
        foreach (var percent in new[] { 0, 1, 10, 25, 50, 100 })
        {
            var seam = Seam(MigrationStage.Canary, percent);
            var moved = tenants.Where(t => StranglerRouter.InCanary(seam, t)).ToHashSet();
            moved.IsSupersetOf(previous).ShouldBeTrue($"raising to {percent}% must never send a migrated tenant back");
            tenants.All(t => StranglerRouter.InCanary(seam, t) == moved.Contains(t)).ShouldBeTrue();
            ((double)moved.Count / tenants.Length).ShouldBe(percent / 100.0, 0.04);
            previous = moved;
        }
    }

    [Fact]
    public void The_bucket_is_stable_across_calls_and_processes()
    {
        StranglerRouter.Bucket("acme").ShouldBe(StranglerRouter.Bucket("acme"));
        StranglerRouter.Bucket("acme").ShouldBeInRange(0, 99);
        StranglerRouter.Bucket("acme").ShouldBe(15);
        StranglerRouter.Bucket("globex").ShouldBe(22);
    }
}
