using Lab.EventSourcing;

namespace Lab.Projections;

public interface IProjection
{
    string Name { get; }

    Task<long?> GetCheckpointAsync(CancellationToken ct);

    /// <summary>Applies the event and moves the checkpoint in the same atomic step.</summary>
    Task ApplyAsync(SubscribedEvent e, CancellationToken ct);

    Task ResetAsync(CancellationToken ct);
}

public interface IReadModelStore<TModel> where TModel : class
{
    Task<TModel?> GetAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<TModel>> ListAsync(string idPrefix, CancellationToken ct);

    /// <summary>Atomic: the document change and the checkpoint commit together, or neither does.</summary>
    Task ApplyAsync(string projection, long position, string id, Func<TModel?, TModel> fold, CancellationToken ct);

    Task CheckpointAsync(string projection, long position, CancellationToken ct);

    Task<long?> GetCheckpointAsync(string projection, CancellationToken ct);

    Task ResetAsync(string projection, CancellationToken ct);
}

public interface IProjectionRebuilder
{
    IReadOnlyCollection<string> Names { get; }

    Task RebuildAsync(string name, CancellationToken ct);
}
