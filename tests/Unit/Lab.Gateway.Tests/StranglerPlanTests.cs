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
}
