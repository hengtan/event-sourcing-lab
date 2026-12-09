using Lab.SharedKernel;

namespace Lab.Sagas;

public enum StepKind { Compensable, Pivot, Retryable }

public sealed record SagaStepContext(Guid SagaId, string StepName, int Attempt)
{
    /// <summary>Stable across retries and resumes. Pass it downstream so the step stays idempotent.</summary>
    public string IdempotencyKey => $"{SagaId:N}:{StepName}";
}

public abstract class SagaStep<TContext>
{
    public abstract string Name { get; }
    public abstract StepKind Kind { get; }

    public abstract Task<Result> ExecuteAsync(TContext context, SagaStepContext step, CancellationToken ct);

    public virtual Task CompensateAsync(TContext context, SagaStepContext step, CancellationToken ct) =>
        Task.CompletedTask;
}
