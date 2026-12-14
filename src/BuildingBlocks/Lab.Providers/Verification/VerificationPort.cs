using System.Text.Json;
using Lab.Banking;
using Lab.SharedKernel;

namespace Lab.Providers.Verification;

public enum SubjectKind
{
    Individual,
    Business,
}

public enum VerificationStatus
{
    Pending,
    Approved,
    Rejected,
    NeedsInfo,
}

/// <summary>The reference is ours and doubles as the provider's idempotency key: starting twice with it returns the same case.</summary>
public sealed record VerificationRequest(string Reference, string TenantId, SubjectKind Subject, string LegalName, string DocumentNumber, string Country);

public sealed record VerificationCase(string CaseId, string Reference, VerificationStatus Status, string? Reason);

/// <summary>A webhook from the verification provider. Delivery is at least once and in any order, so the id is what makes it safe to apply twice.</summary>
public sealed record VerificationEvent(string EventId, string Reference, VerificationStatus Status, string? Reason, DateTimeOffset OccurredAt);

/// <summary>Provider-neutral KYC and KYB. The core never sees a provider's own types.</summary>
public interface IVerificationProvider
{
    Task<VerificationCase> StartAsync(VerificationRequest request, CancellationToken ct);

    Task<VerificationCase?> GetAsync(string reference, CancellationToken ct);
}

public static class VerificationWebhook
{
    public const string Header = "Verification-Signature";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    public static string Serialize(VerificationEvent verificationEvent) => JsonSerializer.Serialize(verificationEvent, Json);

    /// <summary>Checks the signature before anything is read from the body. A forged or replayed webhook never reaches the state machine.</summary>
    public static Result<VerificationEvent> Parse(string secret, string? header, string body, DateTimeOffset now)
    {
        if (!WebhookSignature.Verify(secret, header, body, now))
        {
            return Error.Unauthorized("webhook.bad_signature", "The webhook signature is missing, wrong or too old.");
        }

        try
        {
            return JsonSerializer.Deserialize<VerificationEvent>(body, Json) is { EventId.Length: > 0, Reference.Length: > 0 } parsed && Enum.IsDefined(parsed.Status)
                ? parsed
                : Malformed("The webhook body is not a verification event with a known status.");
        }
        catch (JsonException)
        {
            return Malformed("The webhook body is not valid JSON, or its status is not one this code knows.");
        }
    }

    private static Error Malformed(string message)
    {
        LabMetrics.ExternalOutcomeUnknown("verification_webhook", "unreadable_body");
        return Error.Validation("webhook.malformed", message);
    }
}
