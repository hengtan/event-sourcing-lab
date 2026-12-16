using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Lab.Web;

/// <summary>
/// Gives every error the framework answers on its own (a body that does not bind, a missing or rejected token, an unknown route, a method
/// the route does not take, a body in the wrong media type) the same shape as an error the service writes: an application/problem+json
/// document whose title is a stable code. Without it those answers leave with an empty body and no Content-Type, so a client has nothing
/// to branch on. A response that already carries a body or a Content-Type is never touched. See docs/CODIGOS-DE-ERRO.md.
/// </summary>
public static class FrameworkProblems
{
    public const string BadRequestCode = "request.invalid";
    public const string UnauthorizedCode = "auth.unauthenticated";
    public const string ForbiddenCode = "auth.forbidden";
    public const string NotFoundCode = "route.not_found";
    public const string MethodNotAllowedCode = "request.method_not_allowed";
    public const string NotAcceptableCode = "request.not_acceptable";
    public const string LengthRequiredCode = "request.length_required";
    public const string PayloadTooLargeCode = "request.body_too_large";
    public const string UnsupportedMediaTypeCode = "request.unsupported_media_type";
    public const string HeadersTooLargeCode = "request.headers_too_large";
    public const string ServerErrorCode = "server.error";
    public const string ServiceUnavailableCode = "server.unavailable";

    /// <summary>The stable code for a status the framework answered without a body. A status with no named code still gets one, http.{status}.</summary>
    public static string CodeFor(int status) => status switch
    {
        StatusCodes.Status400BadRequest => BadRequestCode,
        StatusCodes.Status401Unauthorized => UnauthorizedCode,
        StatusCodes.Status403Forbidden => ForbiddenCode,
        StatusCodes.Status404NotFound => NotFoundCode,
        StatusCodes.Status405MethodNotAllowed => MethodNotAllowedCode,
        StatusCodes.Status406NotAcceptable => NotAcceptableCode,
        StatusCodes.Status411LengthRequired => LengthRequiredCode,
        StatusCodes.Status413PayloadTooLarge => PayloadTooLargeCode,
        StatusCodes.Status415UnsupportedMediaType => UnsupportedMediaTypeCode,
        StatusCodes.Status431RequestHeaderFieldsTooLarge => HeadersTooLargeCode,
        StatusCodes.Status500InternalServerError => ServerErrorCode,
        StatusCodes.Status503ServiceUnavailable => ServiceUnavailableCode,
        _ => $"http.{status}",
    };

    public static string DetailFor(int status) => status switch
    {
        StatusCodes.Status400BadRequest => "The request could not be read: a parameter, header or JSON body does not match what this operation takes.",
        StatusCodes.Status401Unauthorized => "Send a valid access token or key. The one sent is missing, expired, revoked or invalid.",
        StatusCodes.Status403Forbidden => "The credentials are valid but may not perform this operation.",
        StatusCodes.Status404NotFound => "No operation answers at this path.",
        StatusCodes.Status405MethodNotAllowed => "This path does not take this method. The Allow header lists the ones it takes.",
        StatusCodes.Status406NotAcceptable => "The service cannot answer in any media type the Accept header asks for.",
        StatusCodes.Status411LengthRequired => "Send a Content-Length with this body.",
        StatusCodes.Status413PayloadTooLarge => "The request body is larger than this service accepts.",
        StatusCodes.Status415UnsupportedMediaType => "Send the body as application/json with a matching Content-Type header.",
        StatusCodes.Status431RequestHeaderFieldsTooLarge => "The request headers are larger than this service accepts.",
        _ => "The request failed. The title is the stable code to branch on.",
    };

    /// <summary>A problem document for a status the framework produced, with its stable code as the title.</summary>
    public static IResult For(int status) => Results.Problem(title: CodeFor(status), detail: DetailFor(status), statusCode: status);

    /// <summary>Writes the problem document for any 4xx or 5xx that leaves the pipeline without a body or a Content-Type.</summary>
    public static IApplicationBuilder UseFrameworkProblems(this IApplicationBuilder app) =>
        app.UseStatusCodePages(context => For(context.HttpContext.Response.StatusCode).ExecuteAsync(context.HttpContext));

    /// <summary>
    /// Stops the problem document for this one response, for a host that relays a status and body it did not write (a proxy), so the
    /// response leaves exactly as it came.
    /// </summary>
    public static void RelayAsIs(this HttpContext context)
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } feature)
        {
            feature.Enabled = false;
        }
    }
}

/// <summary>
/// The minimal API throws <see cref="BadHttpRequestException"/> instead of answering a bare status when it runs in Development, and Kestrel
/// throws it when a body breaks its limits. Both become the same problem document the bare status would have, with the status the
/// exception carries, so the shape does not depend on the environment.
/// </summary>
public sealed class BadRequestExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not BadHttpRequestException bad || httpContext.Response.HasStarted)
        {
            return false;
        }

        await FrameworkProblems.For(bad.StatusCode).ExecuteAsync(httpContext);
        return true;
    }
}

/// <summary>
/// The last exception handler in the chain. Any exception no handler before it claimed (a null reference, a driver error no service maps)
/// becomes the 500 problem document with the stable code server.error, instead of the framework's default title, which is not a code.
/// The exception is still logged by the exception handler middleware; nothing about it reaches the client.
/// </summary>
public sealed class UnhandledExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (httpContext.Response.HasStarted)
        {
            return false;
        }

        await FrameworkProblems.For(StatusCodes.Status500InternalServerError).ExecuteAsync(httpContext);
        return true;
    }
}
