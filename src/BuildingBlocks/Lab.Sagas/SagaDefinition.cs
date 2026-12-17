namespace Lab.Sagas;

/// <summary>Order is enforced: Compensable* then at most one Pivot then Retryable*.</summary>
public sealed class SagaDefinition<TContext>
{
    private SagaDefinition(string name, IReadOnlyList<SagaStep<TContext>> steps)
    {
        Name = name;
        Steps = steps;
        SettlesAt = steps.ToList().FindLastIndex(s => s.Kind != StepKind.Retryable);
    }

    public string Name { get; }
    public IReadOnlyList<SagaStep<TContext>> Steps { get; }

    /// <summary>
    /// The index of the step after which there is no way back: the pivot, or the last step of a saga that has none (every step of such a saga is
    /// compensable). Until it is done, work that a compensation would undo may already be in place.
    /// </summary>
    public int SettlesAt { get; }

    /// <summary>
    /// True while the saga may hold work that a compensation would undo and that neither the settling step nor a finished compensation has closed.
    /// For a transfer that is money in transit: it left the source and has neither reached the destination nor come back. A saga parked on a step
    /// up to the settling one counts even when that step is the first, because it parked there with the step's outcome unknown, so its effect may
    /// have landed.
    /// </summary>
    public bool IsUnsettled(SagaInstance instance) =>
        instance.Status switch
        {
            SagaStatus.Running => instance.NextStep > 0 && instance.NextStep <= SettlesAt,
            SagaStatus.Compensating => instance.CompensationCursor >= 0,
            SagaStatus.NeedsAttention => instance.CompensationCursor >= 0 || instance.NextStep <= SettlesAt,
            _ => false,
        };

    /// <summary>Where a saga parked in NeedsAttention stopped: the step, and whether it was undoing that step or running it. Null for any other status.</summary>
    public SagaParking? ParkingOf(SagaInstance instance)
    {
        if (instance.Status != SagaStatus.NeedsAttention)
        {
            return null;
        }

        return instance.CompensationCursor >= 0
            ? new SagaParking(Steps[Math.Min(instance.CompensationCursor, Steps.Count - 1)].Name, Compensating: true)
            : new SagaParking(Steps[Math.Clamp(instance.NextStep, 0, Steps.Count - 1)].Name, Compensating: false);
    }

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
