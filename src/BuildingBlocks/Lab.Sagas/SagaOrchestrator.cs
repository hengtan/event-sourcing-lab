using System.Text.Json;
using Lab.SharedKernel;

namespace Lab.Sagas;

/// <summary>
/// Persists state after every transition, so a crashed runner resumes from the last
/// persisted step. Steps must be idempotent: a crash between execute and persist re-runs it.
/// </summary>
public sealed class SagaOrchestrator<TContext>(
    SagaDefinition<TContext> definition,
    ISagaStateStore store,
    SagaRetryPolicy retry,
    TimeProvider time)
{
    /// <summary>Records the saga without running it. Repeating it returns the saga that already exists, which makes starting idempotent.</summary>
    public async Task<SagaInstance> StartAsync(Guid sagaId, TContext context, CancellationToken ct)
    {
        if (await store.LoadAsync(sagaId, ct) is { } existing)
        {
            return existing;
        }

        try
        {
            return await store.SaveAsync(NewInstance(sagaId, context), ct);
        }
        catch (SagaConcurrencyException)
        {
            return await store.LoadAsync(sagaId, ct) ?? throw new InvalidOperationException($"Saga '{sagaId}' vanished while starting.");
        }
    }

    public async Task<SagaInstance> RunAsync(Guid sagaId, TContext context, CancellationToken ct) =>
        await DriveAsync(await StartAsync(sagaId, context, ct), ct);

    /// <summary>Continues a saga from its last persisted step. This is the whole crash recovery story.</summary>
    public async Task<SagaInstance> ResumeAsync(Guid sagaId, CancellationToken ct) =>
        await DriveAsync(
            await store.LoadAsync(sagaId, ct) ?? throw new KeyNotFoundException($"Saga '{sagaId}' does not exist."), ct);

    public SagaDefinition<TContext> Definition => definition;

    /// <summary>
    /// Puts a saga parked in NeedsAttention back where it stopped, without saving it. A compensation that ran out of retries goes on from its
    /// cursor, and a forward step that ran out (a retryable one, or one whose outcome stayed unknown) runs again with the same idempotency key, so
    /// a step that did land is not applied twice and its real outcome decides what follows. The caller saves the result, usually in the same
    /// transaction as the record of who asked, and a runner drives it from there.
    /// </summary>
    public Result<SagaInstance> PlanResume(SagaInstance instance)
    {
        if (instance.Status != SagaStatus.NeedsAttention)
        {
            return SagaErrors.NotParked;
        }

        return instance.CompensationCursor >= 0
            ? Touch(instance, SagaStatus.Compensating, "resumed")
            : Touch(instance, SagaStatus.Running, "resumed") with { FailureReason = null };
    }

    /// <summary>
    /// Turns a parked saga to compensation, without saving it, which only a saga parked while compensating may take: its compensation goes on
    /// from the cursor, so no step is undone twice. A saga parked on a forward step is refused. Past the pivot there is nothing a compensation
    /// may undo. Before it, the saga parked because the step's outcome stayed unknown, and no compensation is safe there: leaving the step alone
    /// refunds nothing when its effect did land, and undoing it refunds money that never left when it did not. Only running the step again with
    /// the same idempotency key finds out which, so the caller is told to resume.
    /// </summary>
    public Result<SagaInstance> PlanCompensation(SagaInstance instance)
    {
        if (instance.Status != SagaStatus.NeedsAttention)
        {
            return SagaErrors.NotParked;
        }

        if (instance.CompensationCursor < 0)
        {
            return instance.NextStep > definition.SettlesAt ? SagaErrors.PastPivot : SagaErrors.OutcomeUnknown;
        }

        return Touch(instance, SagaStatus.Compensating, "compensation_forced");
    }

    /// <summary>Resumes a parked saga and drives it to its next stop. For a store without transactions, and for tests.</summary>
    public Task<Result<SagaInstance>> ResumeParkedAsync(Guid sagaId, CancellationToken ct) => ReleaseAsync(sagaId, PlanResume, ct);

    /// <summary>Compensates a parked saga and drives it to its next stop. For a store without transactions, and for tests.</summary>
    public Task<Result<SagaInstance>> CompensateParkedAsync(Guid sagaId, CancellationToken ct) => ReleaseAsync(sagaId, PlanCompensation, ct);

    private async Task<Result<SagaInstance>> ReleaseAsync(Guid sagaId, Func<SagaInstance, Result<SagaInstance>> plan, CancellationToken ct)
    {
        var instance = await store.LoadAsync(sagaId, ct) ?? throw new KeyNotFoundException($"Saga '{sagaId}' does not exist.");
        var planned = plan(instance);
        if (planned.IsFailure)
        {
            return planned.Error;
        }

        return await DriveAsync(await store.SaveAsync(planned.Value, ct), ct);
    }

    private async Task<SagaInstance> DriveAsync(SagaInstance instance, CancellationToken ct)
    {
        var ctx = JsonSerializer.Deserialize<TContext>(instance.ContextJson)!;
        using var scope = CorrelationContext.Begin(instance.CorrelationId ?? CorrelationContext.Current);
        while (!instance.IsTerminal)
        {
            instance = instance.Status == SagaStatus.Running
                ? await AdvanceAsync(instance, ctx, ct)
                : await CompensateAsync(instance, ctx, ct);
        }

        LabMetrics.SagaFinished(definition.Name, System.Text.RegularExpressions.Regex.Replace(instance.Status.ToString(), "(?<!^)([A-Z])", "_$1").ToLowerInvariant());
        return instance;
    }

    private async Task<SagaInstance> AdvanceAsync(SagaInstance instance, TContext ctx, CancellationToken ct)
    {
        if (instance.NextStep >= definition.Steps.Count)
        {
            return await store.SaveAsync(Touch(instance, SagaStatus.Completed, "completed"), ct);
        }

        var step = definition.Steps[instance.NextStep];
        using var span = LabTelemetry.Source.StartActivity($"saga.step {step.Name}");
        span?.SetTag("saga.id", instance.Id.ToString());
        span?.SetTag("saga.step.kind", step.Kind.ToString());
        var (outcome, unknown) = await ExecuteWithRetryAsync(step, instance.Id, ctx, ct);
        var label = outcome.IsSuccess ? "done" : unknown && step.Kind != StepKind.Retryable ? "outcome_unknown" : "failed";
        span?.SetTag("saga.step.outcome", label);
        LabMetrics.SagaStep(definition.Name, step.Name, label);
        if (outcome.IsFailure)
        {
            span?.SetTag("saga.step.error", outcome.Error.Code);
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, outcome.Error.Message);
        }

        if (outcome.IsSuccess)
        {
            return await store.SaveAsync(
                Touch(instance, SagaStatus.Running, $"{step.Name}:done") with { NextStep = instance.NextStep + 1 }, ct);
        }

        if (step.Kind == StepKind.Retryable)
        {
            return await store.SaveAsync(
                Touch(instance, SagaStatus.NeedsAttention, $"{step.Name}:exhausted") with { FailureReason = outcome.Error.Message }, ct);
        }

        if (unknown)
        {
            return await store.SaveAsync(
                Touch(instance, SagaStatus.NeedsAttention, $"{step.Name}:outcome_unknown") with { FailureReason = outcome.Error.Message }, ct);
        }

        return await store.SaveAsync(
            Touch(instance, SagaStatus.Compensating, $"{step.Name}:failed") with
            {
                FailureReason = outcome.Error.Message,
                CompensationCursor = instance.NextStep - 1,
            }, ct);
    }

    private async Task<SagaInstance> CompensateAsync(SagaInstance instance, TContext ctx, CancellationToken ct)
    {
        if (instance.CompensationCursor < 0)
        {
            return await store.SaveAsync(Touch(instance, SagaStatus.Compensated, "compensated"), ct);
        }

        var step = definition.Steps[instance.CompensationCursor];
        using var span = LabTelemetry.Source.StartActivity($"saga.compensate {step.Name}");
        span?.SetTag("saga.id", instance.Id.ToString());
        var done = await TryCompensateAsync(step, instance.Id, ctx, ct);
        span?.SetTag("saga.step.outcome", done ? "compensated" : "exhausted");
        LabMetrics.SagaStep(definition.Name, step.Name, done ? "compensated" : "compensation_exhausted");

        return done
            ? await store.SaveAsync(
                Touch(instance, SagaStatus.Compensating, $"{step.Name}:compensated") with
                {
                    CompensationCursor = instance.CompensationCursor - 1,
                }, ct)
            : await store.SaveAsync(Touch(instance, SagaStatus.NeedsAttention, $"{step.Name}:compensation_exhausted"), ct);
    }

    /// <summary>
    /// Runs a step until it answers. A failed result is an answer: the step says what happened, so a compensable step or the pivot stops at the
    /// first one. An exception is not: the step could not tell whether its effect landed, so it is retried with the same idempotency key, and
    /// when the attempts run out on an exception the outcome is still unknown. The caller then parks the saga instead of compensating, because
    /// undoing the steps before one that may have landed could move the money twice.
    /// </summary>
    private async Task<(Result Outcome, bool Unknown)> ExecuteWithRetryAsync(SagaStep<TContext> step, Guid sagaId, TContext ctx, CancellationToken ct)
    {
        Result last = Error.Failure("saga.step.exhausted", $"Step '{step.Name}' exhausted its retries.");
        var unknown = false;

        for (var attempt = 1; attempt <= retry.MaxAttempts; attempt++)
        {
            try
            {
                var result = await step.ExecuteAsync(ctx, new SagaStepContext(sagaId, step.Name, attempt), ct);
                if (result.IsSuccess || step.Kind != StepKind.Retryable)
                {
                    return (result, false);
                }

                last = result;
                unknown = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = Error.Failure("saga.step.exception", ex.Message);
                unknown = true;
            }

            await DelayAsync(attempt, ct);
        }

        return (last, unknown);
    }

    private async Task<bool> TryCompensateAsync(SagaStep<TContext> step, Guid sagaId, TContext ctx, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= retry.MaxAttempts; attempt++)
        {
            try
            {
                await step.CompensateAsync(ctx, new SagaStepContext(sagaId, step.Name, attempt), ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await DelayAsync(attempt, ct);
            }
        }

        return false;
    }

    private async Task DelayAsync(int attempt, CancellationToken ct)
    {
        var delay = retry.Backoff(attempt);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, time, ct);
        }
    }

    private SagaInstance NewInstance(Guid sagaId, TContext context) =>
        new(sagaId, definition.Name, SagaStatus.Running, 0, -1, JsonSerializer.Serialize(context), 0, null, [], time.GetUtcNow(), CorrelationContext.Current, time.GetUtcNow(), []);

    private SagaInstance Touch(SagaInstance instance, SagaStatus status, string entry) =>
        instance with
        {
            Status = status,
            History = [.. instance.History, entry],
            Timeline = [.. instance.Timeline ?? [], new SagaHistoryEntry(entry, time.GetUtcNow())],
            UpdatedAt = time.GetUtcNow(),
        };
}
