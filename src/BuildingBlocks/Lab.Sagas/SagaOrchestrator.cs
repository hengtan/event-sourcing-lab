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
        var outcome = await ExecuteWithRetryAsync(step, instance.Id, ctx, ct);
        span?.SetTag("saga.step.outcome", outcome.IsSuccess ? "done" : "failed");
        LabMetrics.SagaStep(definition.Name, step.Name, outcome.IsSuccess ? "done" : "failed");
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

    private async Task<Result> ExecuteWithRetryAsync(SagaStep<TContext> step, Guid sagaId, TContext ctx, CancellationToken ct)
    {
        Result last = Error.Failure("saga.step.exhausted", $"Step '{step.Name}' exhausted its retries.");

        for (var attempt = 1; attempt <= retry.MaxAttempts; attempt++)
        {
            try
            {
                var result = await step.ExecuteAsync(ctx, new SagaStepContext(sagaId, step.Name, attempt), ct);
                if (result.IsSuccess || step.Kind != StepKind.Retryable)
                {
                    return result;
                }

                last = result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = Error.Failure("saga.step.exception", ex.Message);
            }

            await DelayAsync(attempt, ct);
        }

        return last;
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
