using Lab.Banking;
using Lab.Providers.Verification;

namespace Lab.Providers.Tests;

public sealed class OnboardingTests
{
    private const string Secret = "kyc-secret";
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new(T0);

    private static Onboarding Person(string document = "AB123456") =>
        Onboarding.Start(Guid.NewGuid(), "uk", SubjectKind.Individual, "Ana Souza", document, "gb", [], T0).Value;

    private static Onboarding Company(string document = "12345678") =>
        Onboarding.Start(Guid.NewGuid(), "uk", SubjectKind.Business, "Acme Ltd", document, "gb", ["Ana Souza"], T0).Value;

    private (FakeVerificationProvider Provider, OnboardingProcess Process) Rig()
    {
        var provider = new FakeVerificationProvider(_clock);
        return (provider, new OnboardingProcess(provider, _clock));
    }

    [Fact]
    public void An_application_needs_a_name_a_document_and_a_country()
    {
        Onboarding.Start(Guid.NewGuid(), "uk", SubjectKind.Individual, " ", "AB123456", "GB", [], T0).Error.Code.ShouldBe("onboarding.incomplete");
        Onboarding.Start(Guid.NewGuid(), "uk", SubjectKind.Individual, "Ana", "", "GB", [], T0).Error.Code.ShouldBe("onboarding.incomplete");
    }

    [Fact]
    public void A_business_needs_at_least_one_beneficial_owner()
    {
        Onboarding.Start(Guid.NewGuid(), "uk", SubjectKind.Business, "Acme Ltd", "12345678", "GB", [], T0)
            .Error.Code.ShouldBe("onboarding.beneficial_owners_required");
    }

    [Fact]
    public async Task A_clean_person_is_approved_at_once_and_can_then_be_activated()
    {
        var (_, process) = Rig();

        var submitted = (await process.SubmitAsync(Person(), default)).Value;

        submitted.Status.ShouldBe(OnboardingStatus.Approved);
        submitted.Activate(T0).Value.Status.ShouldBe(OnboardingStatus.Active);
    }

    [Fact]
    public async Task Nothing_is_activated_before_approval()
    {
        var (_, process) = Rig();
        var pending = (await process.SubmitAsync(Person("AB123222"), default)).Value;

        pending.Status.ShouldBe(OnboardingStatus.UnderReview);
        pending.Activate(T0).Error.Code.ShouldBe("onboarding.not_approved");
        Person().Activate(T0).Error.Code.ShouldBe("onboarding.not_approved");
    }

    [Fact]
    public async Task A_rejection_is_final_even_if_an_approval_arrives_later()
    {
        var (provider, process) = Rig();
        var rejected = (await process.SubmitAsync(Person("AB123000"), default)).Value;
        rejected.Status.ShouldBe(OnboardingStatus.Rejected);
        rejected.Reason.ShouldBe("document_mismatch");

        var late = provider.Decide(rejected.Reference, VerificationStatus.Approved);
        var after = rejected.Apply(late, T0).Value;

        after.Status.ShouldBe(OnboardingStatus.Rejected);
        after.History[^1].Action.ShouldBe("ignored");
        after.Activate(T0).Error.Code.ShouldBe("onboarding.not_approved");
    }

    [Fact]
    public async Task Needing_info_goes_back_under_review_and_then_to_approval()
    {
        var (provider, process) = Rig();
        var asked = (await process.SubmitAsync(Person("AB123111"), default)).Value;
        asked.Status.ShouldBe(OnboardingStatus.NeedsInfo);
        asked.Reason.ShouldBe("proof_of_address");

        var back = asked.ProvideInfo("utility bill uploaded", T0).Value;
        back.Status.ShouldBe(OnboardingStatus.UnderReview);

        var approved = back.Apply(provider.Decide(asked.Reference, VerificationStatus.Approved), T0).Value;
        approved.Status.ShouldBe(OnboardingStatus.Approved);
        approved.Reason.ShouldBeNull();
    }

    [Fact]
    public void Information_can_only_be_provided_when_it_was_asked_for()
    {
        Person().ProvideInfo("anything", T0).Error.Code.ShouldBe("onboarding.wrong_state");
    }

    [Fact]
    public async Task A_business_with_unclear_ownership_is_asked_for_the_owners()
    {
        var (_, process) = Rig();

        var asked = (await process.SubmitAsync(Company("12345333"), default)).Value;

        asked.Status.ShouldBe(OnboardingStatus.NeedsInfo);
        asked.Reason.ShouldBe("beneficial_owners");
    }

    [Fact]
    public async Task The_same_event_applied_twice_changes_nothing()
    {
        var (provider, process) = Rig();
        var reviewing = (await process.SubmitAsync(Person("AB123222"), default)).Value;
        var approval = provider.Decide(reviewing.Reference, VerificationStatus.Approved);

        var once = reviewing.Apply(approval, T0).Value;
        var twice = once.Apply(approval, T0).Value;

        twice.ShouldBe(once);
        twice.Version.ShouldBe(once.Version);
    }

    [Fact]
    public async Task Submitting_twice_opens_one_case_and_one_review()
    {
        var (provider, process) = Rig();
        var application = Person();

        var first = (await process.SubmitAsync(application, default)).Value;
        var second = (await process.SubmitAsync(application, default)).Value;

        provider.CasesCreated.ShouldBe(1);
        second.CaseId.ShouldBe(first.CaseId);
        second.Status.ShouldBe(OnboardingStatus.Approved);
    }

    [Fact]
    public async Task A_provider_outage_surfaces_and_a_retry_with_the_same_reference_does_not_duplicate()
    {
        var (provider, process) = Rig();
        var application = Person();
        provider.FailNext(1);

        await Should.ThrowAsync<ProviderUnavailableException>(() => process.SubmitAsync(application, default));
        var retried = (await process.SubmitAsync(application, default)).Value;

        retried.Status.ShouldBe(OnboardingStatus.Approved);
        provider.CasesCreated.ShouldBe(1);
    }

    [Fact]
    public async Task A_signed_webhook_moves_the_onboarding_and_a_forged_one_does_not()
    {
        var (provider, process) = Rig();
        var reviewing = (await process.SubmitAsync(Person("AB123222"), default)).Value;
        var body = VerificationWebhook.Serialize(provider.Decide(reviewing.Reference, VerificationStatus.Approved));

        var forged = process.Handle(reviewing, Secret, WebhookSignature.Sign("wrong-secret", T0, body), body);
        var tampered = process.Handle(reviewing, Secret, WebhookSignature.Sign(Secret, T0, body), body.Replace("Approved", "Rejected", StringComparison.Ordinal));
        var genuine = process.Handle(reviewing, Secret, WebhookSignature.Sign(Secret, T0, body), body);

        forged.Error.Code.ShouldBe("webhook.bad_signature");
        tampered.Error.Code.ShouldBe("webhook.bad_signature");
        genuine.Value.Status.ShouldBe(OnboardingStatus.Approved);
    }

    [Fact]
    public async Task A_replayed_webhook_is_refused_once_its_timestamp_is_too_old()
    {
        var (provider, process) = Rig();
        var reviewing = (await process.SubmitAsync(Person("AB123222"), default)).Value;
        var body = VerificationWebhook.Serialize(provider.Decide(reviewing.Reference, VerificationStatus.Approved));
        var header = WebhookSignature.Sign(Secret, T0, body);

        _clock.Now = T0.AddMinutes(30);

        process.Handle(reviewing, Secret, header, body).Error.Code.ShouldBe("webhook.bad_signature");
    }

    [Fact]
    public async Task A_webhook_for_another_onboarding_is_refused()
    {
        var (provider, process) = Rig();
        var mine = (await process.SubmitAsync(Person("AB123222"), default)).Value;
        var other = (await process.SubmitAsync(Person("CD123222"), default)).Value;
        var body = VerificationWebhook.Serialize(provider.Decide(other.Reference, VerificationStatus.Approved));

        process.Handle(mine, Secret, WebhookSignature.Sign(Secret, T0, body), body).Error.Code.ShouldBe("webhook.wrong_subject");
    }

    [Fact]
    public async Task A_late_pending_event_never_moves_an_approved_onboarding_back()
    {
        var (_, process) = Rig();
        var approved = (await process.SubmitAsync(Person(), default)).Value;
        var stale = new VerificationEvent("evt_stale", approved.Reference, VerificationStatus.NeedsInfo, "proof_of_address", T0);

        var after = approved.Apply(stale, T0).Value;

        after.Status.ShouldBe(OnboardingStatus.Approved);
        after.AppliedEvents.ShouldContain("evt_stale");
    }
}
