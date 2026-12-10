using Lab.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;

namespace Lab.Web;

/// <summary>Marks a write that needs the Idempotency-Key header, so the published contract says so and a generated client sends it.</summary>
public sealed record IdempotencyKeyRequired;

/// <summary>Marks an operation guarded by the X-Admin-Key header, so the contract tells a client to send it and that a wrong key is a 401.</summary>
public sealed record AdminKeyRequired;

public static class OpenApiConventions
{
    public static TBuilder RequiresIdempotencyKey<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new IdempotencyKeyRequired());

    public static TBuilder RequiresAdminKey<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new AdminKeyRequired());

    public const string AdminKeyHeader = "X-Admin-Key";

    /// <summary>
    /// The document carries no server address, so it is the same wherever it was fetched and the client picks the base URL.
    /// Every operation advertises the optional correlation header, and marked writes advertise the required idempotency key.
    /// A nullable property of a request type is optional on the wire and carries no default, so the generated client does not force callers to send null.
    /// </summary>
    public static IServiceCollection AddLabOpenApi(this IServiceCollection services) =>
        services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Servers.Clear();
                return Task.CompletedTask;
            });
            options.AddSchemaTransformer((schema, context, _) =>
            {
                if (context.JsonTypeInfo.Type.Name.EndsWith("Request", StringComparison.Ordinal) && schema.Properties is { Count: > 0 })
                {
                    foreach (var optional in schema.Properties.Where(p => p.Value.Nullable).ToList())
                    {
                        schema.Required.Remove(optional.Key);
                        optional.Value.Default = null;
                    }
                }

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
                    foreach (var success in operation.Responses.Where(r => r.Key.StartsWith('2')))
                    {
                        success.Value.Headers ??= new Dictionary<string, OpenApiHeader>();
                        success.Value.Headers[IdempotencyScope.ReplayedHeader] = new OpenApiHeader
                        {
                            Description = "Present and \"true\" when this response is the stored result of an earlier call with the same Idempotency-Key.",
                            Schema = new OpenApiSchema { Type = "string" },
                        };
                    }
                }

                if (context.Description.ActionDescriptor.EndpointMetadata.OfType<AdminKeyRequired>().Any())
                {
                    operation.Parameters.Add(Header(AdminKeyHeader, required: true, "Operator key. A missing or wrong key is a 401."));
                    operation.Responses.TryAdd("401", new OpenApiResponse { Description = "Unauthorized" });
                }

                operation.Responses.TryAdd("default", new OpenApiResponse
                {
                    Description = "Any other error. The body is a problem document whose title is the stable error code to branch on.",
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/problem+json"] = new()
                        {
                            Schema = ProblemSchema(),
                        },
                    },
                });
                return Task.CompletedTask;
            });
        });

    private static OpenApiSchema ProblemSchema() => new()
    {
        Type = "object",
        Description = "RFC 9457 problem document. title carries the stable error code, for example account.insufficient_funds.",
        Properties = new Dictionary<string, OpenApiSchema>
        {
            ["type"] = new() { Type = "string", Nullable = true },
            ["title"] = new() { Type = "string", Nullable = true, Description = "Stable, machine-readable error code." },
            ["status"] = new() { Type = "integer", Format = "int32", Nullable = true },
            ["detail"] = new() { Type = "string", Nullable = true, Description = "Human-readable explanation." },
            ["instance"] = new() { Type = "string", Nullable = true },
        },
    };

    private static OpenApiParameter Header(string name, bool required, string description) => new()
    {
        Name = name,
        In = ParameterLocation.Header,
        Required = required,
        Description = description,
        Schema = new OpenApiSchema { Type = "string" },
    };
}
