using System.Security.Claims;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;

namespace Lab.Accounts.Api;

public static class EventFeedEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapEventFeedEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/events", ListAsync).WithTags("Events").WithName("listTenantEvents").RequireCustomer()
            .Produces<TenantEventPageResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status403Forbidden);
        return app;
    }

    /// <summary>
    /// The feed spans every account of a tenant, so only callers that act for the whole tenant read it: a service token bound to
    /// the tenant or staff of the tenant. A customer would see other customers' money, and a platform token names no tenant.
    /// </summary>
    private static async Task<IResult> ListAsync(
        string? after, int? limit, ClaimsPrincipal user, IConfiguration configuration, TenantCatalog catalog, TenantEventFeed feed, CancellationToken ct)
    {
        var tenantId = TenantCatalog.DefaultTenant;
        if (configuration.IsEnabled())
        {
            if (!(user.IsService() || user.IsStaff()) || user.Tenant() is null)
            {
                return Error.Forbidden("events.forbidden", "The event feed is read by a service token or staff bound to one tenant.").ToProblem();
            }

            var admitted = catalog.Admit(user.Tenant());
            if (admitted.IsFailure)
            {
                return admitted.Error.ToProblem();
            }

            tenantId = admitted.Value.Id;
        }

        var page = await feed.ReadAsync(tenantId, after, limit, ct);
        if (page.IsFailure)
        {
            return page.Error.ToProblem();
        }

        return Results.Ok(new TenantEventPageResponse(
            [.. page.Value.Items.Select(ToResponse)], page.Value.Next, page.Value.HasMore));
    }

    private static TenantEventResponse ToResponse(FeedItem item)
    {
        var e = JsonSerializer.Deserialize<AccountIntegrationEvent>(item.Payload, Json)!;
        return new TenantEventResponse(item.Cursor, e.EventId, e.Type, e.AccountId, e.Version, e.OccurredAt, e.Data);
    }
}
