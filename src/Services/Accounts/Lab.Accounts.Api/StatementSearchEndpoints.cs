using System.Security.Claims;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.Api;

public static class StatementSearchEndpoints
{
    public static IServiceCollection AddStatementSearchLanguages(this IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IStatementSearchLanguage, CatalogSearchLanguage>());

    public static IEndpointRouteBuilder MapStatementSearchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/accounts/{id:guid}/statement/search", SearchAsync).WithTags("Accounts").WithName("searchStatement").RequireCustomer()
            .Produces<StatementSearchResponse>().ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }

    /// <summary>Another tenant's account and another customer's account both answer 404, so a guessed id does not even confirm it exists.</summary>
    private static async Task<IResult> SearchAsync(
        Guid id, string? q, int? limit, int? offset, ClaimsPrincipal user, IConfiguration configuration,
        IAccountLedger ledger, StatementSearch search, CancellationToken ct)
    {
        var account = await ledger.GetAsync(id, ct);
        if (account is null || !user.TenantAllows(configuration, account.TenantId)
            || !(user.IsService() || user.IsStaff() || user.MayActFor(configuration, account.HolderId)))
        {
            return Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem();
        }

        var page = await search.SearchAsync(account.TenantId, id, q, limit, offset, ct);
        return page.IsFailure
            ? page.Error.ToProblem()
            : Results.Ok(new StatementSearchResponse(
                id, q!.Trim(), page.Value.Match, page.Value.Offset, page.Value.Limit, page.Value.NextOffset,
                [.. page.Value.Hits.Select(h => new StatementSearchHitResponse(
                    JournalProjector.IdOf(id, h.Line.Revision), h.Line.Kind, h.Line.EventType, h.Line.Amount, h.Line.At, h.Line.Reference,
                    h.Line.Merchant, h.Line.CounterpartyAccountId, h.Line.CorrelationId, h.Line.Revision, h.Rank))]));
    }
}

/// <summary>Reads the tenant's locale from the catalog. A tenant the catalog does not know falls back to the platform baseline.</summary>
public sealed class CatalogSearchLanguage(TenantCatalog catalog) : IStatementSearchLanguage
{
    public string LocaleOf(string tenantId) => catalog.Find(tenantId)?.Locale ?? TenantCatalog.PlatformBaseline.Locale;
}
