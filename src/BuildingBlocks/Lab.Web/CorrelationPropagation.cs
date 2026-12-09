using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Web;

/// <summary>Copies the current correlation id onto every outgoing call, so the next service continues the same trail.</summary>
public sealed class CorrelationPropagationHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (CorrelationContext.Current is { } id && !request.Headers.Contains(CorrelationContext.HttpHeader))
        {
            request.Headers.Add(CorrelationContext.HttpHeader, id);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

public static class CorrelationPropagationExtensions
{
    public static IHttpClientBuilder AddCorrelationPropagation(this IHttpClientBuilder builder)
    {
        builder.Services.AddTransient<CorrelationPropagationHandler>();
        return builder.AddHttpMessageHandler<CorrelationPropagationHandler>();
    }
}
