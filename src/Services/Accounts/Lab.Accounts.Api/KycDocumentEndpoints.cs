using System.Security.Claims;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;

namespace Lab.Accounts.Api;

public static class KycDocumentEndpoints
{
    public static IEndpointRouteBuilder MapKycDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        var kyc = app.MapGroup("/kyc-documents").WithTags("KYC").RequireCustomer();
        kyc.MapPost("/", StartAsync).WithName("startKycUpload").RequiresIdempotencyKey()
            .Produces<KycUploadResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        kyc.MapGet("/{id:guid}/upload", ResumeAsync).WithName("getKycUpload")
            .Produces<KycUploadResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        kyc.MapPost("/{id:guid}/complete", CompleteAsync).WithName("completeKycUpload")
            .Produces<KycDocumentResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        kyc.MapGet("/{id:guid}", GetAsync).WithName("getKycDocument")
            .Produces<KycDocumentResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }

    /// <summary>
    /// Tenant and owner scoped. A document of another customer, or of another tenant, answers 404 like a document that does not exist, so an
    /// id that is not yours confirms nothing. Staff of the same tenant may read and download.
    /// </summary>
    private static bool Visible(ClaimsPrincipal user, IConfiguration configuration, KycDocument document) =>
        user.TenantAllows(configuration, document.TenantId) && (user.IsStaff() || user.MayActFor(configuration, document.HolderId));

    private static IResult NotFound(Guid id) => Error.NotFound("kyc.not_found", $"KYC document '{id}' was not found.").ToProblem();

    private static async Task<IResult> StartAsync(
        StartKycUploadRequest body, HttpRequest request, ClaimsPrincipal user, IConfiguration configuration, KycDocuments kyc, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (!kyc.Available)
        {
            return KycDocumentErrors.Unavailable.ToProblem();
        }

        if (!user.MayActFor(configuration, body.HolderId))
        {
            return Error.Forbidden("kyc.forbidden", "A document can only be uploaded by the customer it belongs to.").ToProblem();
        }

        var tenantId = user.Tenant() ?? TenantCatalog.DefaultTenant;
        var session = await kyc.StartAsync(
            new KycUploadRequest(tenantId, body.HolderId, key, body.Kind, body.FileName, body.ContentType, body.SizeBytes), ct);
        return session.IsFailure
            ? session.Error.ToProblem()
            : Results.Created($"/kyc-documents/{session.Value.Document.Id}", ToResponse(session.Value));
    }

    private static async Task<IResult> ResumeAsync(Guid id, ClaimsPrincipal user, IConfiguration configuration, KycDocuments kyc, CancellationToken ct)
    {
        if (!kyc.Available)
        {
            return KycDocumentErrors.Unavailable.ToProblem();
        }

        var document = await kyc.FindAsync(id, ct);
        if (document is null || !Visible(user, configuration, document) || !user.MayActFor(configuration, document.HolderId))
        {
            return NotFound(id);
        }

        var session = await kyc.ResumeAsync(document, ct);
        return session.IsFailure ? session.Error.ToProblem() : Results.Ok(ToResponse(session.Value));
    }

    private static async Task<IResult> CompleteAsync(Guid id, ClaimsPrincipal user, IConfiguration configuration, KycDocuments kyc, CancellationToken ct)
    {
        if (!kyc.Available)
        {
            return KycDocumentErrors.Unavailable.ToProblem();
        }

        var document = await kyc.FindAsync(id, ct);
        if (document is null || !Visible(user, configuration, document) || !user.MayActFor(configuration, document.HolderId))
        {
            return NotFound(id);
        }

        var completed = await kyc.CompleteAsync(document, ct);
        return completed.IsFailure
            ? completed.Error.ToProblem()
            : Results.Accepted($"/kyc-documents/{id}", ToResponse(kyc.View(completed.Value)));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, IConfiguration configuration, KycDocuments kyc, CancellationToken ct)
    {
        if (!kyc.Available)
        {
            return KycDocumentErrors.Unavailable.ToProblem();
        }

        var document = await kyc.FindAsync(id, ct);
        return document is null || !Visible(user, configuration, document) ? NotFound(id) : Results.Ok(ToResponse(kyc.View(document)));
    }

    private static KycUploadResponse ToResponse(KycUploadSession s) => new(
        s.Document.Id, s.Document.Status, s.Document.SizeBytes, s.Document.PartSize, s.Document.PartCount, s.Document.UploadExpiresAt,
        s.UploadedParts.Select(p => new KycUploadedPartResponse(p.PartNumber, p.Size, p.ETag)).ToList(),
        s.PendingParts.Select(p => new KycPendingPartResponse(p.PartNumber, p.Size, p.Url.AbsoluteUri, p.UrlExpiresAt)).ToList());

    private static KycDocumentResponse ToResponse(KycDocumentView v) => new(
        v.Document.Id, v.Document.HolderId, v.Document.Kind, v.Document.FileName, v.Document.ContentType, v.Document.SizeBytes, v.Document.Status,
        v.Document.CreatedAt, v.Document.UploadExpiresAt, v.Document.UploadedAt, v.Document.DecidedAt,
        v.Document.Status == KycDocumentStatus.Rejected && v.Document.RejectionCode is { } code
            ? new KycRejectionResponse(code, v.Document.RejectionMessage ?? code)
            : null,
        v.DownloadUrl?.AbsoluteUri, v.DownloadExpiresAt);
}
