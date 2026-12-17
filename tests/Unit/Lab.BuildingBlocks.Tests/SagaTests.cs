using Lab.InMemory;
using Lab.Sagas;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public sealed record Ctx(string Label);

public sealed class ScriptedStep(
    string name,
    StepKind kind,
    List<string> log,
    Func<int, Result>? execute = null,
    Func<int, bool>? compensationFails = null) : SagaStep<Ctx>
{
    public override string Name => name;
    public override StepKind Kind => kind;

    public override Task<Result> ExecuteAsync(Ctx context, SagaStepContext step, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        log.Add($"exec:{name}:{step.Attempt}");
        return Task.FromResult(execute?.Invoke(step.Attempt) ?? Result.Success());
    }

    public override Task CompensateAsync(Ctx context, SagaStepContext step, CancellationToken ct)
    {
        log.Add($"comp:{name}:{step.Attempt}");
        if (compensationFails?.Invoke(step.Attempt) == true)
        {
            throw new InvalidOperationException("compensation failed");
        }

        return Task.CompletedTask;
    }
}

/// <summary>A step that cannot tell whether its effect landed while <paramref name="unreachable"/> says so, and records the key of every attempt.</summary>
public sealed class KeyRecordingStep(string name, StepKind kind, List<string> keys, Func<bool> unreachable) : SagaStep<Ctx>
{
    public override string Name => name;
    public override StepKind Kind => kind;

    public override Task<Result> ExecuteAsync(Ctx context, SagaStepContext step, CancellationToken ct)
    {
        keys.Add(step.IdempotencyKey);
        return unreachable() ? throw new HttpRequestException("no answer") : Task.FromResult(Result.Success());
    }
}

public class SagaTests
{
    private static readonly Result Fail = Error.BusinessRule("x", "business failure");

    private static SagaOrchestrator<Ctx> Orchestrator(
        SagaDefinition<Ctx> def, InMemorySagaStateStore? store = null, int attempts = 3) =>
        new(def, store ?? new InMemorySagaStateStore(), SagaRetryPolicy.Immediate(attempts), TimeProvider.System);

    [Fact]
    public async Task Happy_path_runs_every_step_in_order()
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("b", StepKind.Pivot, log),
            new ScriptedStep("c", StepKind.Retryable, log));

        var result = await Orchestrator(def).RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);

        result.Status.ShouldBe(SagaStatus.Completed);
        log.ShouldBe(["exec:a:1", "exec:b:1", "exec:c:1"]);
    }

    [Fact]
    public async Task Pivot_failure_compensates_earlier_steps_in_reverse()
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("b", StepKind.Compensable, log),
            new ScriptedStep("p", StepKind.Pivot, log, _ => Fail),
            new ScriptedStep("r", StepKind.Retryable, log));

        var result = await Orchestrator(def).RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);

        result.Status.ShouldBe(SagaStatus.Compensated);
        log.ShouldBe(["exec:a:1", "exec:b:1", "exec:p:1", "comp:b:1", "comp:a:1"]);
    }

    [Fact]
    public async Task Retryable_failure_after_the_pivot_never_undoes_the_saga()
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("p", StepKind.Pivot, log),
            new ScriptedStep("r", StepKind.Retryable, log, _ => Fail));

        var result = await Orchestrator(def).RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);

        result.Status.ShouldBe(SagaStatus.NeedsAttention);
        log.Count(l => l.StartsWith("exec:r", StringComparison.Ordinal)).ShouldBe(3);
        log.ShouldNotContain(l => l.StartsWith("comp:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Retryable_step_recovers_after_transient_failures()
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("p", StepKind.Pivot, log),
            new ScriptedStep("r", StepKind.Retryable, log, attempt => attempt < 3 ? Fail : Result.Success()));

        var result = await Orchestrator(def).RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);

        result.Status.ShouldBe(SagaStatus.Completed);
    }

    [Fact]
    public async Task Compensation_is_retried_and_parks_the_saga_when_it_keeps_failing()
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log, compensationFails: _ => true),
            new ScriptedStep("p", StepKind.Pivot, log, _ => Fail));

        var result = await Orchestrator(def).RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);

        result.Status.ShouldBe(SagaStatus.NeedsAttention);
        log.Count(l => l.StartsWith("comp:a", StringComparison.Ordinal)).ShouldBe(3);
    }

    [Fact]
    public async Task A_crashed_runner_resumes_without_repeating_finished_steps()
    {
        var log = new List<string>();
        using var cts = new CancellationTokenSource();
        var store = new InMemorySagaStateStore();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log, _ => { cts.Cancel(); return Result.Success(); }),
            new ScriptedStep("p", StepKind.Pivot, log));
        var id = Guid.NewGuid();

        await Should.ThrowAsync<OperationCanceledException>(
            () => Orchestrator(def, store).RunAsync(id, new Ctx("x"), cts.Token));

        var afterCrash = await store.LoadAsync(id, CancellationToken.None);
        var resumed = await Orchestrator(def, store).RunAsync(id, new Ctx("x"), CancellationToken.None);

        afterCrash.ShouldNotBeNull();
        afterCrash.Status.ShouldBe(SagaStatus.Running);
        afterCrash.NextStep.ShouldBe(1);
        resumed.Status.ShouldBe(SagaStatus.Completed);
        log.Count(l => l.StartsWith("exec:a", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task Terminal_saga_is_not_executed_again()
    {
        var log = new List<string>();
        var store = new InMemorySagaStateStore();
        var def = SagaDefinition<Ctx>.Create("s", new ScriptedStep("a", StepKind.Compensable, log));
        var id = Guid.NewGuid();

        await Orchestrator(def, store).RunAsync(id, new Ctx("x"), CancellationToken.None);
        await Orchestrator(def, store).RunAsync(id, new Ctx("x"), CancellationToken.None);

        log.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_pivot_whose_outcome_stays_unknown_parks_without_undoing_anything_and_a_resume_runs_it_again_with_the_same_key()
    {
        var log = new List<string>();
        var keys = new List<string>();
        var unreachable = true;
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new KeyRecordingStep("p", StepKind.Pivot, keys, () => unreachable),
            new ScriptedStep("r", StepKind.Retryable, log));
        var orchestrator = Orchestrator(def);
        var id = Guid.NewGuid();

        var parked = await orchestrator.RunAsync(id, new Ctx("x"), CancellationToken.None);
        unreachable = false;
        var resumed = await orchestrator.ResumeParkedAsync(id, CancellationToken.None);

        parked.Status.ShouldBe(SagaStatus.NeedsAttention);
        parked.NextStep.ShouldBe(1);
        parked.CompensationCursor.ShouldBe(-1);
        parked.History.ShouldBe(["a:done", "p:outcome_unknown"]);
        parked.FailureReason.ShouldBe("no answer");
        def.IsUnsettled(parked).ShouldBeTrue();
        def.ParkingOf(parked).ShouldBe(new SagaParking("p", Compensating: false));
        resumed.Value.Status.ShouldBe(SagaStatus.Completed);
        log.ShouldBe(["exec:a:1", "exec:r:1"]);
        keys.Distinct().ShouldBe([$"{id:N}:p"]);
        keys.Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_first_step_whose_outcome_stays_unknown_parks_as_unsettled_because_it_may_have_landed()
    {
        var keys = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s", new KeyRecordingStep("a", StepKind.Compensable, keys, () => true), new ScriptedStep("p", StepKind.Pivot, []));

        var parked = await Orchestrator(def).RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);

        parked.Status.ShouldBe(SagaStatus.NeedsAttention);
        parked.NextStep.ShouldBe(0);
        def.IsUnsettled(parked).ShouldBeTrue();
        keys.Count.ShouldBe(3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_saga_parked_with_an_unknown_outcome_refuses_a_forced_compensation_and_stays_parked_until_a_resume_settles_it(int unknownAt)
    {
        var log = new List<string>();
        var keys = new List<string>();
        var unreachable = true;
        var def = SagaDefinition<Ctx>.Create("s",
            unknownAt == 0 ? new KeyRecordingStep("a", StepKind.Compensable, keys, () => unreachable) : new ScriptedStep("a", StepKind.Compensable, log),
            unknownAt == 1 ? new KeyRecordingStep("p", StepKind.Pivot, keys, () => unreachable) : new ScriptedStep("p", StepKind.Pivot, log),
            new ScriptedStep("r", StepKind.Retryable, log));
        var store = new InMemorySagaStateStore();
        var orchestrator = Orchestrator(def, store);
        var id = Guid.NewGuid();

        var parked = await orchestrator.RunAsync(id, new Ctx("x"), CancellationToken.None);
        var compensated = await orchestrator.CompensateParkedAsync(id, CancellationToken.None);
        var stored = await store.LoadAsync(id, CancellationToken.None);
        unreachable = false;
        var resumed = await orchestrator.ResumeParkedAsync(id, CancellationToken.None);

        parked.History[^1].ShouldBe($"{(unknownAt == 0 ? "a" : "p")}:outcome_unknown");
        orchestrator.PlanCompensation(parked).Error.ShouldBe(SagaErrors.OutcomeUnknown);
        compensated.IsFailure.ShouldBeTrue();
        compensated.Error.ShouldBe(SagaErrors.OutcomeUnknown);
        stored!.Status.ShouldBe(SagaStatus.NeedsAttention);
        stored.Version.ShouldBe(parked.Version);
        def.IsUnsettled(stored).ShouldBeTrue();
        resumed.Value.Status.ShouldBe(SagaStatus.Completed);
        log.ShouldNotContain(l => l.StartsWith("comp:", StringComparison.Ordinal));
        resumed.Value.History.ShouldNotContain("compensation_forced");
    }

    [Fact]
    public async Task A_parked_compensation_resumes_from_its_cursor_and_finishes_once()
    {
        var log = new List<string>();
        var broken = true;
        var store = new InMemorySagaStateStore();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("b", StepKind.Compensable, log, compensationFails: _ => broken),
            new ScriptedStep("p", StepKind.Pivot, log, _ => Fail),
            new ScriptedStep("r", StepKind.Retryable, log));
        var orchestrator = Orchestrator(def, store);
        var id = Guid.NewGuid();

        var parked = await orchestrator.RunAsync(id, new Ctx("x"), CancellationToken.None);
        broken = false;
        var resumed = await orchestrator.ResumeParkedAsync(id, CancellationToken.None);
        var again = await orchestrator.ResumeParkedAsync(id, CancellationToken.None);

        parked.Status.ShouldBe(SagaStatus.NeedsAttention);
        parked.CompensationCursor.ShouldBe(1);
        def.IsUnsettled(parked).ShouldBeTrue();
        def.ParkingOf(parked).ShouldBe(new SagaParking("b", Compensating: true));
        resumed.IsSuccess.ShouldBeTrue();
        resumed.Value.Status.ShouldBe(SagaStatus.Compensated);
        def.IsUnsettled(resumed.Value).ShouldBeFalse();
        again.IsFailure.ShouldBeTrue();
        again.Error.ShouldBe(SagaErrors.NotParked);
        log.ShouldBe(["exec:a:1", "exec:b:1", "exec:p:1", "comp:b:1", "comp:b:2", "comp:b:3", "comp:b:1", "comp:a:1"]);
        resumed.Value.History.ShouldContain("resumed");
    }

    [Fact]
    public async Task A_saga_parked_past_its_pivot_resumes_forward_and_refuses_a_compensation()
    {
        var log = new List<string>();
        var broken = true;
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("p", StepKind.Pivot, log),
            new ScriptedStep("r", StepKind.Retryable, log, _ => broken ? Fail : Result.Success()));
        var orchestrator = Orchestrator(def);
        var id = Guid.NewGuid();

        var parked = await orchestrator.RunAsync(id, new Ctx("x"), CancellationToken.None);
        var compensated = await orchestrator.CompensateParkedAsync(id, CancellationToken.None);
        broken = false;
        var resumed = await orchestrator.ResumeParkedAsync(id, CancellationToken.None);

        parked.Status.ShouldBe(SagaStatus.NeedsAttention);
        def.IsUnsettled(parked).ShouldBeFalse();
        def.ParkingOf(parked).ShouldBe(new SagaParking("r", Compensating: false));
        compensated.IsFailure.ShouldBeTrue();
        compensated.Error.ShouldBe(SagaErrors.PastPivot);
        resumed.Value.Status.ShouldBe(SagaStatus.Completed);
        resumed.Value.FailureReason.ShouldBeNull();
        log.Count(l => l.StartsWith("exec:a", StringComparison.Ordinal)).ShouldBe(1);
        log.Count(l => l.StartsWith("exec:p", StringComparison.Ordinal)).ShouldBe(1);
        log.ShouldNotContain(l => l.StartsWith("comp:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Forcing_the_compensation_of_a_parked_compensation_goes_on_from_its_cursor_without_undoing_a_step_twice()
    {
        var log = new List<string>();
        var broken = true;
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log, compensationFails: _ => broken),
            new ScriptedStep("b", StepKind.Compensable, log),
            new ScriptedStep("p", StepKind.Pivot, log, _ => Fail));
        var orchestrator = Orchestrator(def);
        var id = Guid.NewGuid();

        var parked = await orchestrator.RunAsync(id, new Ctx("x"), CancellationToken.None);
        broken = false;
        var compensated = await orchestrator.CompensateParkedAsync(id, CancellationToken.None);

        parked.CompensationCursor.ShouldBe(0);
        def.ParkingOf(parked).ShouldBe(new SagaParking("a", Compensating: true));
        compensated.Value.Status.ShouldBe(SagaStatus.Compensated);
        log.Count(l => l.StartsWith("comp:b", StringComparison.Ordinal)).ShouldBe(1);
        compensated.Value.History.ShouldContain("compensation_forced");
    }

    [Fact]
    public async Task Only_a_parked_saga_can_be_resumed_or_compensated_by_hand()
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s", new ScriptedStep("a", StepKind.Compensable, log), new ScriptedStep("p", StepKind.Pivot, log));
        var orchestrator = Orchestrator(def);
        var completed = await orchestrator.RunAsync(Guid.NewGuid(), new Ctx("x"), CancellationToken.None);
        var running = completed with { Status = SagaStatus.Running, NextStep = 1 };

        orchestrator.PlanResume(completed).Error.ShouldBe(SagaErrors.NotParked);
        orchestrator.PlanCompensation(completed).Error.ShouldBe(SagaErrors.NotParked);
        orchestrator.PlanResume(running).Error.ShouldBe(SagaErrors.NotParked);
        orchestrator.PlanCompensation(running).Error.ShouldBe(SagaErrors.NotParked);
        log.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(SagaStatus.Running, 0, -1, false)]
    [InlineData(SagaStatus.Running, 1, -1, true)]
    [InlineData(SagaStatus.Running, 2, -1, true)]
    [InlineData(SagaStatus.Running, 3, -1, false)]
    [InlineData(SagaStatus.Compensating, 2, 1, true)]
    [InlineData(SagaStatus.Compensating, 2, 0, true)]
    [InlineData(SagaStatus.Compensating, 2, -1, false)]
    [InlineData(SagaStatus.NeedsAttention, 2, 0, true)]
    [InlineData(SagaStatus.NeedsAttention, 0, -1, true)]
    [InlineData(SagaStatus.NeedsAttention, 2, -1, true)]
    [InlineData(SagaStatus.NeedsAttention, 3, -1, false)]
    [InlineData(SagaStatus.Completed, 4, -1, false)]
    [InlineData(SagaStatus.Compensated, 2, -1, false)]
    public void Unsettled_means_work_a_compensation_would_undo_is_in_place_and_nothing_has_closed_it(
        SagaStatus status, int nextStep, int cursor, bool unsettled)
    {
        var log = new List<string>();
        var def = SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("b", StepKind.Compensable, log),
            new ScriptedStep("p", StepKind.Pivot, log),
            new ScriptedStep("r", StepKind.Retryable, log));
        var instance = new SagaInstance(Guid.NewGuid(), "s", status, nextStep, cursor, "{}", 1, null, [], DateTimeOffset.UtcNow);

        def.SettlesAt.ShouldBe(2);
        def.IsUnsettled(instance).ShouldBe(unsettled);
    }

    [Fact]
    public void A_saga_without_a_pivot_holds_unsettled_work_until_its_last_step_is_done()
    {
        var log = new List<string>();
        var noPivot = SagaDefinition<Ctx>.Create("s", new ScriptedStep("a", StepKind.Compensable, log), new ScriptedStep("b", StepKind.Compensable, log));
        var running = new SagaInstance(Guid.NewGuid(), "s", SagaStatus.Running, 1, -1, "{}", 1, null, [], DateTimeOffset.UtcNow);

        noPivot.SettlesAt.ShouldBe(1);
        noPivot.IsUnsettled(running).ShouldBeTrue();
        noPivot.IsUnsettled(running with { NextStep = 2 }).ShouldBeFalse();
    }

    [Fact]
    public void Definition_enforces_compensable_pivot_retryable_order()
    {
        var log = new List<string>();

        Should.Throw<ArgumentException>(() => SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("r", StepKind.Retryable, log),
            new ScriptedStep("p", StepKind.Pivot, log)));

        Should.Throw<ArgumentException>(() => SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("p", StepKind.Pivot, log),
            new ScriptedStep("c", StepKind.Compensable, log)));

        Should.Throw<ArgumentException>(() => SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("p1", StepKind.Pivot, log),
            new ScriptedStep("p2", StepKind.Pivot, log)));

        Should.Throw<ArgumentException>(() => SagaDefinition<Ctx>.Create("s",
            new ScriptedStep("a", StepKind.Compensable, log),
            new ScriptedStep("a", StepKind.Pivot, log)));
    }
}
