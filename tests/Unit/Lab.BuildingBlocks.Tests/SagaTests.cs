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
