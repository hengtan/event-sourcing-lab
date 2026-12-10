using Lab.Accounts.Application;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Accounts.Api;

/// <summary>A customer may touch only the accounts it holds. The holder comes from the aggregate itself, so ownership needs no table of its own.</summary>
public sealed class AccountOwnerFilter(IConfiguration configuration) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (configuration.IsEnabled() && !http.User.IsService()
            && http.Request.RouteValues["id"] is string raw && Guid.TryParse(raw, out var id)
            && await http.RequestServices.GetRequiredService<IAccountLedger>().GetAsync(id, http.RequestAborted) is { } view
            && !http.User.MayActFor(configuration, view.HolderId))
        {
            return Error.Forbidden("account.forbidden", "This account belongs to another customer.").ToProblem();
        }

        return await next(context);
    }
}
