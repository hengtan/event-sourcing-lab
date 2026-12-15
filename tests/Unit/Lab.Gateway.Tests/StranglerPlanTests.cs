using Lab.Gateway.Strangler;
using Microsoft.AspNetCore.Http;

namespace Lab.Gateway.Tests;

public sealed class StranglerPlanTests
{
    private static StranglerOptions Options(Action<SeamOptions>? movements = null, Action<SeamOptions>? customers = null)
    {
        var options = new StranglerOptions();
        var m = new SeamOptions();
        m.Routes.Add("GET /accounts/{accountId}/statement");
        m.Routes.Add("POST /transfers");
        movements?.Invoke(m);
        options.Seams["movements"] = m;
        if (customers is not null)
        {
            var c = new SeamOptions();
            c.Routes.Add("GET /customers/{customerId}");
            customers(c);
            options.Seams["customers"] = c;
        }

        return options;
    }

    [Fact]
    public void A_retired_seam_refuses_the_rollback_switch()
    {
        StranglerPlan.Compile(Options(m => { m.Stage = MigrationStage.Retired; m.Rollback = true; }), out var errors);
        errors.ShouldContain(e => e.Contains("retired", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void The_canary_percentage_must_be_a_percentage(int percent)
    {
        StranglerPlan.Compile(Options(m => m.CanaryPercent = percent), out var errors);
        errors.ShouldHaveSingleItem();
    }

    [Fact]
    public void A_route_belongs_to_one_seam_only()
    {
        StranglerPlan.Compile(Options(customers: c => c.Routes.Add("post /transfers")), out var errors);
        errors.ShouldContain(e => e.Contains("POST /transfers", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/accounts/{id}/statement")]
    [InlineData("GET accounts")]
    [InlineData("GET /accounts/{")]
    public void A_malformed_route_is_refused(string spec)
    {
        StranglerPlan.Compile(Options(m => m.Routes.Add(spec)), out var errors);
        errors.ShouldHaveSingleItem();
    }

    [Fact]
    public void Two_seams_move_independently_and_match_their_own_routes()
    {
        var plan = StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Canary, c => c.Stage = MigrationStage.Retired), out var errors);
        errors.ShouldBeEmpty();

        plan.TryMatch("GET", new PathString("/accounts/42/statement"), out var seam, out var route).ShouldBeTrue();
        seam.Name.ShouldBe("movements");
        route.Template.ShouldBe("/accounts/{accountId}/statement");
        plan.TryMatch("GET", new PathString("/customers/9"), out seam, out _).ShouldBeTrue();
        seam.Stage.ShouldBe(MigrationStage.Retired);
        plan.TryMatch("POST", new PathString("/transfers"), out seam, out _).ShouldBeTrue();
        seam.Name.ShouldBe("movements");
    }

    [Fact]
    public void Paths_and_methods_outside_every_seam_are_left_alone()
    {
        var plan = StranglerPlan.Compile(Options(), out _);
        plan.TryMatch("DELETE", new PathString("/accounts/42/statement"), out _, out _).ShouldBeFalse();
        plan.TryMatch("GET", new PathString("/accounts/42/statement/extra"), out _, out _).ShouldBeFalse();
        plan.TryMatch("GET", new PathString("/accounts/42"), out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void A_stage_outside_the_five_is_refused()
    {
        StranglerPlan.Compile(Options(m => m.Stage = (MigrationStage)7), out var errors);
        errors.ShouldContain(e => e.Contains("Stage", StringComparison.Ordinal));
    }

    [Fact]
    public void A_head_request_follows_the_get_route_of_its_seam()
    {
        var plan = StranglerPlan.Compile(Options(), out _);
        plan.TryMatch("HEAD", new PathString("/accounts/42/statement"), out var seam, out var route).ShouldBeTrue();
        seam.Name.ShouldBe("movements");
        route.Method.ShouldBe("GET");
        plan.TryMatch("HEAD", new PathString("/transfers"), out _, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(MigrationStage.Cutover)]
    [InlineData(MigrationStage.Legacy)]
    public void A_retired_seam_cannot_move_back_on_a_reload(MigrationStage stage)
    {
        var current = StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Retired), out _);
        var next = StranglerPlan.Compile(Options(m => m.Stage = stage), out var errors);
        errors.ShouldBeEmpty();
        StranglerPlan.TransitionErrors(current, next).ShouldContain(e => e.Contains("retired", StringComparison.Ordinal));
    }

    [Fact]
    public void A_retired_seam_cannot_be_dropped_or_lose_a_route_on_a_reload()
    {
        var current = StranglerPlan.Compile(Options(customers: c => c.Stage = MigrationStage.Retired), out _);
        StranglerPlan.TransitionErrors(current, StranglerPlan.Compile(Options(), out _)).ShouldHaveSingleItem();

        var shrunk = new StranglerOptions();
        foreach (var (name, seam) in Options(customers: c => c.Stage = MigrationStage.Retired).Seams)
        {
            shrunk.Seams[name] = seam;
        }

        shrunk.Seams["customers"].Routes.Clear();
        shrunk.Seams["customers"].Routes.Add("GET /customers/{customerId}/orders");
        StranglerPlan.TransitionErrors(current, StranglerPlan.Compile(shrunk, out _)).ShouldHaveSingleItem();
    }

    [Fact]
    public void Every_other_move_is_allowed_on_a_reload()
    {
        var retired = StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Retired), out _);
        StranglerPlan.TransitionErrors(retired, StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Retired), out _)).ShouldBeEmpty();

        var cutover = StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Cutover), out _);
        StranglerPlan.TransitionErrors(cutover, StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Legacy), out _)).ShouldBeEmpty();
        StranglerPlan.TransitionErrors(cutover, StranglerPlan.Compile(Options(m => m.Stage = MigrationStage.Retired), out _)).ShouldBeEmpty();
    }
}
