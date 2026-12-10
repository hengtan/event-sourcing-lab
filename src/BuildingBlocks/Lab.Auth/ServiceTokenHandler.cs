using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Auth;

/// <summary>Service to service calls carry a short lived token with the service role, so an internal caller never borrows a customer identity.</summary>
public sealed class ServiceTokenHandler(IServiceProvider services, string serviceName) : DelegatingHandler
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization is null && services.GetService<TokenIssuer>() is { } issuer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(serviceName, LabRoles.Service, Lifetime).Value);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

public static class ServiceTokenExtensions
{
    public static IHttpClientBuilder AddServiceToken(this IHttpClientBuilder builder, string serviceName) =>
        builder.AddHttpMessageHandler(sp => new ServiceTokenHandler(sp, serviceName));
}
