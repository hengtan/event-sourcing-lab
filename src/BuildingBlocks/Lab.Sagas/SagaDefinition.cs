namespace Lab.Sagas;

/// <summary>Order is enforced: Compensable* then at most one Pivot then Retryable*.</summary>
public sealed class SagaDefinition<TContext>
{
    private SagaDefinition(string name, IReadOnlyList<SagaStep<TContext>> steps)
    {
        Name = name;
        Steps = steps;
    }

    public string Name { get; }
    public IReadOnlyList<SagaStep<TContext>> Steps { get; }

    public static SagaDefinition<TContext> Create(string name, params SagaStep<TContext>[] steps)
    {
        if (steps.Length == 0)
        {
            throw new ArgumentException("A saga needs at least one step.", nameof(steps));
        }

        if (steps.Select(s => s.Name).Distinct().Count() != steps.Length)
        {
            throw new ArgumentException("Step names must be unique.", nameof(steps));
        }

        var pivotSeen = false;
        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case StepKind.Compensable when pivotSeen:
                    throw new ArgumentException($"Compensable step '{step.Name}' cannot come after the pivot.", nameof(steps));
                case StepKind.Pivot when pivotSeen:
                    throw new ArgumentException("A saga has at most one pivot.", nameof(steps));
                case StepKind.Retryable when !pivotSeen:
                    throw new ArgumentException($"Retryable step '{step.Name}' must come after the pivot.", nameof(steps));
                case StepKind.Pivot:
                    pivotSeen = true;
                    break;
            }
        }

        return new SagaDefinition<TContext>(name, steps);
    }
}
