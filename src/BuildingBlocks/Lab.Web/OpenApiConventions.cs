using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;

namespace Lab.Web;

/// <summary>Marks a write that needs the Idempotency-Key header, so the published contract says so and a generated client sends it.</summary>
public sealed record IdempotencyKeyRequired;

public static class OpenApiConventions
{
    public static TBuilder RequiresIdempotencyKey<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new IdempotencyKeyRequired());

    /// <summary>
    /// The document carries no server address, so it is the same wherever it was fetched and the client picks the base URL.
    /// Every operation advertises the optional correlation header, and marked writes advertise the required idempotency key.
    /// </summary>
    public static IServiceCollection AddLabOpenApi(this IServiceCollection services) =>
        services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Servers.Clear();
                return Task.CompletedTask;
            });
            options.AddOperationTransformer((operation, context, _) =>
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(Header(
                    LabWebExtensions.CorrelationIdHeader, required: false,
                    "Optional. Ties this call to everything it causes. The same id is returned on the response."));
                if (context.Description.ActionDescriptor.EndpointMetadata.OfType<IdempotencyKeyRequired>().Any())
                {
                    operation.Parameters.Add(Header(
                        LabWebExtensions.IdempotencyKeyHeader, required: true,
                        "Unique key of this write. Repeating it returns the first result instead of doing the work again."));
                }

                return Task.CompletedTask;
            });
        });

    private static OpenApiParameter Header(string name, bool required, string description) => new()
    {
        Name = name,
        In = ParameterLocation.Header,
        Required = required,
        Description = description,
        Schema = new OpenApiSchema { Type = "string" },
    };
}
