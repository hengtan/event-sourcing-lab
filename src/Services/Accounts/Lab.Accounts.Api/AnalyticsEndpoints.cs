using System.Globalization;
using System.Security.Claims;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;

namespace Lab.Accounts.Api;

public static class AnalyticsEndpoints
{
    public static IEndpointRouteBuilder MapAnalyticsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/tenant-admin/analytics", GetAsync).WithTags("Tenant admin").WithName("getTenantAnalytics").RequireTenantAdmin()
            .Produces<TenantAnalyticsResponse>().ProducesProblem(StatusCodes.Status400BadRequest);
        return app;
    }

    /// <summary>The tenant comes only from the token, never from the request, so an admin cannot ask for another tenant's numbers.</summary>
    private static async Task<IResult> GetAsync(
        DateOnly? from, DateOnly? to, string? currency, ClaimsPrincipal user, IConfiguration configuration, TenantCatalog catalog,
        TenantAnalytics analytics, CancellationToken ct)
    {
        var tenant = user.Tenant();
        if (tenant is null && configuration.IsEnabled())
        {
            return Error.Forbidden("analytics.tenant_required", "Analytics belong to one tenant, and this token carries none.").ToProblem();
        }

        tenant ??= TenantCatalog.DefaultTenant;
        var series = await analytics.SeriesAsync(tenant, currency ?? (catalog.Find(tenant) ?? TenantCatalog.PlatformBaseline).Currency, from, to, ct);
        if (series.IsFailure)
        {
            return series.Error.ToProblem();
        }

        var s = series.Value;
        return Results.Ok(new TenantAnalyticsResponse(
            s.TenantId, s.Currency, s.TimeZone, s.Exponent, s.From.ToString(), s.To.ToString(), s.LastMovementAt, MovementTypes.All,
            [.. s.Weeks.Select(w => new AnalyticsWeekResponse(w.Week.ToString(), w.Week.Start, w.PriorWeek?.ToString(), [.. w.Movements.Select(ToResponse)]))],
            [.. s.Totals.Select(ToResponse)]));
    }

    private static AnalyticsMovementResponse ToResponse(AnalyticsPoint p) =>
        new(p.Type, p.Count, Minor(p.TotalMinor), p.PriorCount, Minor(p.PriorTotalMinor), p.CountDelta, Minor(p.TotalDeltaMinor), p.TotalChangeBasisPoints);

    private static string Minor(long amount) => amount.ToString(CultureInfo.InvariantCulture);

    private static string? Minor(long? amount) => amount is { } a ? Minor(a) : null;
}
