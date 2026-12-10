using Lab.SharedKernel;

namespace Lab.Providers.Verification;

public enum OnboardingStatus
{
    Draft,
    UnderReview,
    NeedsInfo,
    Approved,
    Rejected,
    Active,
}

public sealed record OnboardingHistoryEntry(DateTimeOffset At, string Action, string? Note);

/// <summary>
/// One person or company becoming a customer. The provider decides identity, but this is where the rules live: nothing opens an account
/// before approval, a rejection is final, a late or repeated webhook never moves the state backwards, and the same event applied twice changes nothing.
/// </summary>
public sealed record Onboarding(
    Guid Id, string TenantId, SubjectKind Subject, string LegalName, string DocumentNumber, string Country, IReadOnlyList<string> BeneficialOwners,
    OnboardingStatus Status, string? CaseId, string? Reason, IReadOnlyList<string> AppliedEvents, int Version, IReadOnlyList<OnboardingHistoryEntry> History)
{
    public bool IsFinal => Status is OnboardingStatus.Rejected or OnboardingStatus.Active;

    public string Reference => Id.ToString("N");

    public static Result<Onboarding> Start(
        Guid id, string tenantId, SubjectKind subject, string legalName, string documentNumber, string country, IReadOnlyList<string> beneficialOwners, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(legalName) || string.IsNullOrWhiteSpace(documentNumber) || string.IsNullOrWhiteSpace(country))
        {
            return OnboardingErrors.IncompleteApplication;
        }

        if (subject == SubjectKind.Business && beneficialOwners.Count == 0)
        {
            return OnboardingErrors.BeneficialOwnersRequired;
        }

        return new Onboarding(
            id, tenantId, subject, legalName.Trim(), documentNumber.Trim(), country.Trim().ToUpperInvariant(), beneficialOwners, OnboardingStatus.Draft, null, null, [], 1,
            [new OnboardingHistoryEntry(now, "started", subject.ToString())]);
    }

    public VerificationRequest ToRequest() => new(Reference, TenantId, Subject, LegalName, DocumentNumber, Country);

    /// <summary>The application went to the provider. Asking again with the same case changes nothing.</summary>
    public Result<Onboarding> BeginReview(string caseId, DateTimeOffset now)
    {
        if (Status == OnboardingStatus.UnderReview && CaseId == caseId)
        {
            return this;
        }

        return Status != OnboardingStatus.Draft
            ? OnboardingErrors.WrongState(Status, "begin a review")
            : Next(OnboardingStatus.UnderReview, "submitted", caseId, now, caseId: caseId);
    }

    public Result<Onboarding> Apply(VerificationEvent verificationEvent, DateTimeOffset now)
    {
        if (AppliedEvents.Contains(verificationEvent.EventId))
        {
            return this;
        }

        if (Status == OnboardingStatus.Draft)
        {
            return OnboardingErrors.WrongState(Status, "apply a verification result");
        }

        var recorded = this with { AppliedEvents = [.. AppliedEvents, verificationEvent.EventId] };
        var target = verificationEvent.Status switch
        {
            VerificationStatus.Approved => OnboardingStatus.Approved,
            VerificationStatus.Rejected => OnboardingStatus.Rejected,
            VerificationStatus.NeedsInfo => OnboardingStatus.NeedsInfo,
            _ => Status,
        };

        var movesForward = Status is OnboardingStatus.UnderReview or OnboardingStatus.NeedsInfo && target != Status;
        if (!movesForward)
        {
            return recorded with
            {
                Version = Version + 1,
                History = [.. History, verificationEvent.Status == VerificationStatus.Pending
                    ? new OnboardingHistoryEntry(now, "pending", "The provider is still reviewing.")
                    : new OnboardingHistoryEntry(now, "ignored", $"{verificationEvent.Status} arrived while {Status}")],
            };
        }

        return recorded.Next(target, target.ToString().ToLowerInvariant(), verificationEvent.Reason, now, reason: verificationEvent.Reason);
    }

    /// <summary>The customer sent what the provider asked for. The same case goes back under review.</summary>
    public Result<Onboarding> ProvideInfo(string note, DateTimeOffset now) =>
        Status == OnboardingStatus.NeedsInfo
            ? Next(OnboardingStatus.UnderReview, "info_provided", note, now, reason: null)
            : OnboardingErrors.WrongState(Status, "provide information");

    public Result<Onboarding> Activate(DateTimeOffset now)
    {
        if (Status == OnboardingStatus.Active)
        {
            return this;
        }

        return Status == OnboardingStatus.Approved
            ? Next(OnboardingStatus.Active, "activated", null, now, reason: null)
            : OnboardingErrors.NotApproved(Status);
    }

    private Onboarding Next(OnboardingStatus status, string action, string? note, DateTimeOffset now, string? caseId = null, string? reason = null) =>
        this with
        {
            Status = status, CaseId = caseId ?? CaseId, Reason = reason, Version = Version + 1,
            History = [.. History, new OnboardingHistoryEntry(now, action, note)],
        };
}

public static class OnboardingErrors
{
    public static readonly Error IncompleteApplication = Error.Validation("onboarding.incomplete", "Name, document and country are required.");
    public static readonly Error BeneficialOwnersRequired = Error.Validation("onboarding.beneficial_owners_required", "A business needs at least one beneficial owner.");

    public static Error WrongState(OnboardingStatus status, string action) =>
        Error.BusinessRule("onboarding.wrong_state", $"Cannot {action} while the onboarding is {status}.");

    public static Error NotApproved(OnboardingStatus status) =>
        Error.BusinessRule("onboarding.not_approved", $"An account cannot be opened while the onboarding is {status}.");
}

/// <summary>Drives the provider and the state machine together. Starting twice is safe because the provider and the machine are both idempotent.</summary>
public sealed class OnboardingProcess(IVerificationProvider provider, TimeProvider time)
{
    public async Task<Result<Onboarding>> SubmitAsync(Onboarding onboarding, CancellationToken ct)
    {
        var verification = await provider.StartAsync(onboarding.ToRequest(), ct);
        var reviewing = onboarding.BeginReview(verification.CaseId, time.GetUtcNow());
        if (reviewing.IsFailure)
        {
            return reviewing;
        }

        var synchronous = new VerificationEvent($"sync:{verification.CaseId}:{verification.Status}", onboarding.Reference, verification.Status, verification.Reason, time.GetUtcNow());
        return reviewing.Value.Apply(synchronous, time.GetUtcNow());
    }

    public Result<Onboarding> Handle(Onboarding onboarding, string secret, string? signature, string body)
    {
        var parsed = VerificationWebhook.Parse(secret, signature, body, time.GetUtcNow());
        if (parsed.IsFailure)
        {
            return parsed.Error;
        }

        return string.Equals(parsed.Value.Reference, onboarding.Reference, StringComparison.Ordinal)
            ? onboarding.Apply(parsed.Value, time.GetUtcNow())
            : Error.Validation("webhook.wrong_subject", "The event belongs to another onboarding.");
    }
}
