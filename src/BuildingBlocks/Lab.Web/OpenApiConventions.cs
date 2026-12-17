using Lab.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;

namespace Lab.Web;

/// <summary>Marks a write that needs the Idempotency-Key header, so the published contract says so and a generated client sends it.</summary>
public sealed record IdempotencyKeyRequired;

/// <summary>Marks a route whose unsafe methods (POST, PUT, PATCH, DELETE) are writes for the shared limiter and the write capacity bulkhead, without advertising an Idempotency-Key in the contract.</summary>
public sealed record WritesOnUnsafeMethods;

/// <summary>Marks an operation guarded by the X-Admin-Key header, so the contract tells a client to send it and that a wrong key is a 401.</summary>
public sealed record AdminKeyRequired;

/// <summary>Marks a projection read that honours X-Min-Revision, so the contract advertises the header and the 409 with Retry-After.</summary>
public sealed record MinRevisionAccepted;

public static class OpenApiConventions
{
    public const string MinRevisionHeader = "X-Min-Revision";

    public static TBuilder AcceptsMinRevision<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new MinRevisionAccepted());

    public static TBuilder RequiresIdempotencyKey<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new IdempotencyKeyRequired());

    /// <summary>The admin key is the credential, so the route skips the bearer fallback and the handler checks the key.</summary>
    public static TBuilder RequiresAdminKey<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new AdminKeyRequired()).AllowAnonymous();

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

                if (context.Description.ActionDescriptor.EndpointMetadata.OfType<MinRevisionAccepted>().Any())
                {
                    operation.Parameters.Add(Header(
                        MinRevisionHeader, required: false,
                        "Optional. The version a write of yours returned. The read waits a short, bounded time for the projection to reach it, then answers with data at least that fresh or a 409."));
                    var behind = Throttled("The projection did not reach X-Min-Revision within the wait bound. The title is projection.behind and the body names minRevision and currentRevision. Retry after the time in Retry-After, or read /ledger for the current value.");
                    behind.Headers["Retry-After"].Description = "Seconds to wait before reading again.";
                    operation.Responses["409"] = behind;
                }

                if (context.Description.ActionDescriptor.EndpointMetadata.OfType<AdminKeyRequired>().Any())
                {
                    operation.Parameters.Add(Header(AdminKeyHeader, required: true, "Operator key. A missing or wrong key is a 401."));
                    operation.Responses.TryAdd("401", new OpenApiResponse { Description = "Unauthorized" });
                }

                if (context.Description.RelativePath?.StartsWith("health", StringComparison.Ordinal) != true)
                {
                    Throttle(operation, "429", context.Description.ActionDescriptor.EndpointMetadata.OfType<IdempotencyKeyRequired>().Any()
                        ? "Too many requests. The title is rate_limited when this caller passed its own limit, or tenant_quota_exceeded when the whole tenant used its shared write quota (the body then names tenant, quota and windowSeconds). Wait the time in Retry-After and try again."
                        : "Too many requests from this caller. Wait the time in Retry-After and try again. The title is rate_limited.");
                }

                if (context.Description.ActionDescriptor.EndpointMetadata.OfType<IdempotencyKeyRequired>().Any())
                {
                    if (operation.Responses.TryGetValue("409", out var conflict))
                    {
                        Throttle(operation, "409", InProgressDescription);
                        conflict.Description = InProgressDescription;
                    }

                    Throttle(operation, "503", context.Description.ActionDescriptor.EndpointMetadata.OfType<UnknownOutcomeSettledOnRepeat>().Any()
                        ? StoreUnansweredDescription + " On this endpoint the repeat finds a write that was applied, never applies it twice and answers with the result."
                        : StoreUnansweredDescription + " Check the resource before you send a new request for the same intent.");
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

    /// <summary>
    /// Gives every declared error response that names no body (the 401 and 403 of a bearer route, the 401 of an admin route, a bare
    /// <c>Produces(404)</c>) the problem document the service now always writes, so a generated client types it. Registered after the
    /// auth conventions, because those add the 401 and 403 this fills in.
    /// </summary>
    public static IServiceCollection AddLabProblemResponses(this IServiceCollection services) =>
        services.Configure<OpenApiOptions>("v1", o => o.AddOperationTransformer((operation, _, _) =>
        {
            foreach (var (code, response) in operation.Responses)
            {
                if ((code.StartsWith('4') || code.StartsWith('5')) && response.Content is not { Count: > 0 })
                {
                    response.Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/problem+json"] = new() { Schema = ProblemSchema() },
                    };
                }
            }

            return Task.CompletedTask;
        }));

    private const string StoreUnansweredDescription =
        "The service is at its write capacity, a dependency is saturated, or the event store stopped answering. Repeat the same request with the same Idempotency-Key after the time in Retry-After. The title is service_saturated, or tenant_quota_unavailable when the tenant quota store cannot answer and the service is set to fail closed: in both cases nothing was done. The title store.unavailable means the event store did not answer a read in time, so the request stopped before it finished. The title store.outcome_unknown means the event store did not confirm a write in time, so it may or may not have been applied.";

    private const string InProgressDescription =
        "Conflict. A title of idempotency.in_progress means an earlier request with the same Idempotency-Key still holds its reservation: nothing new was done, so repeat the same request with the same key after the time in Retry-After. Any other title is a conflict with the state of the resource.";

    private static void Throttle(OpenApiOperation operation, string code, string description)
    {
        var added = Throttled(description);
        if (!operation.Responses.TryGetValue(code, out var existing))
        {
            operation.Responses[code] = added;
            return;
        }

        existing.Headers ??= new Dictionary<string, OpenApiHeader>();
        existing.Headers.TryAdd("Retry-After", added.Headers["Retry-After"]);
    }

    private static OpenApiResponse Throttled(string description) => new()
    {
        Description = description,
        Headers = new Dictionary<string, OpenApiHeader>
        {
            ["Retry-After"] = new OpenApiHeader
            {
                Description = "Seconds to wait before trying again.",
                Schema = new OpenApiSchema { Type = "integer", Format = "int32" },
            },
        },
        Content = new Dictionary<string, OpenApiMediaType>
        {
            ["application/problem+json"] = new() { Schema = ProblemSchema() },
        },
    };

    private static OpenApiSchema ProblemSchema() => new()
    {
        Type = "object",
        Description = "RFC 9457 problem document. title carries the stable error code, for example account.insufficient_funds.",
        Properties = new Dictionary<string, OpenApiSchema>
        {
            ["type"] = new() { Type = "string", Nullable = true },
            ["title"] = new() { Type = "string", Nullable = true, Description = "Stable, machine-readable error code. Every code a service can return is listed in contracts/errors/catalog.json." },
            ["status"] = new() { Type = "integer", Format = "int32", Nullable = true },
            ["detail"] = new() { Type = "string", Nullable = true, Description = "Human-readable explanation." },
            ["instance"] = new() { Type = "string", Nullable = true },
            [LabRateLimiting.RetryAfterField] = new() { Type = "integer", Format = "int32", Nullable = true, Description = "Only on 429, 503 and a 409 idempotency.in_progress: seconds to wait, the same value as the Retry-After header." },
            [LabTenantQuota.TenantField] = new() { Type = "string", Nullable = true, Description = "Only on tenant_quota_exceeded: the tenant whose shared write quota is used up." },
            [LabTenantQuota.QuotaField] = new() { Type = "integer", Format = "int32", Nullable = true, Description = "Only on tenant_quota_exceeded: writes the tenant may make per window." },
            [LabTenantQuota.WindowField] = new() { Type = "integer", Format = "int32", Nullable = true, Description = "Only on tenant_quota_exceeded: length of the quota window in seconds." },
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
