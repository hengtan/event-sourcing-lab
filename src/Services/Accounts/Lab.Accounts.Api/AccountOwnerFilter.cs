using Lab.Accounts.Application;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Accounts.Api;

/// <summary>
/// A caller sees only the accounts of its own tenant, and a customer only the ones it holds. Both facts come from the aggregate itself.
/// Another tenant's account answers exactly like one that does not exist, so a guessed id leaks nothing.
/// </summary>
public sealed class AccountOwnerFilter(IConfiguration configuration) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (configuration.IsEnabled()
            && http.Request.RouteValues["id"] is string raw && Guid.TryParse(raw, out var id)
            && await http.RequestServices.GetRequiredService<IAccountLedger>().GetAsync(id, http.RequestAborted) is { } view)
        {
            if (!http.User.TenantAllows(configuration, view.TenantId))
            {
                return Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem();
            }

            if (!http.User.IsService() && !http.User.IsStaff() && !http.User.MayActFor(configuration, view.HolderId))
            {
                return Error.Forbidden("account.forbidden", "This account belongs to another customer.").ToProblem();
            }
        }

        return await next(context);
    }
}
