namespace Lab.Projections;

/// <summary>Position of the last event a consumer fully handled, for consumers that have no read model of their own.</summary>
public interface ICheckpointStore
{
    Task<long?> GetAsync(string name, CancellationToken ct);

    Task SaveAsync(string name, long position, CancellationToken ct);

    Task ResetAsync(string name, CancellationToken ct);
}
