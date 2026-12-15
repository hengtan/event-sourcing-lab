using Lab.Projections;

namespace Lab.InMemory;

/// <summary>One lock covers the document, its checkpoint and the checkpoint's fence, mirroring the atomicity of the real store.</summary>
public sealed class InMemoryReadModelStore<TModel> : IReadModelStore<TModel> where TModel : class
{
    private readonly Dictionary<string, TModel> _docs = [];
    private readonly Dictionary<string, long> _checkpoints = [];
    private readonly InMemoryFences _fences = new();
    private readonly Lock _gate = new();

    public Task<TModel?> GetAsync(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_docs.GetValueOrDefault(id));
        }
    }

    public Task<IReadOnlyList<TModel>> ListAsync(string idPrefix, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<TModel> list = _docs.Where(d => d.Key.StartsWith(idPrefix, StringComparison.Ordinal)).Select(d => d.Value).ToList();
            return Task.FromResult(list);
        }
    }

    public Task ApplyAsync(string projection, long position, string id, Func<TModel?, TModel> fold, CancellationToken ct)
    {
        lock (_gate)
        {
            _fences.Claim(projection);
            _docs[id] = fold(_docs.GetValueOrDefault(id));
            _checkpoints[projection] = position;
        }

        return Task.CompletedTask;
    }

    public Task CheckpointAsync(string projection, long position, CancellationToken ct)
    {
        lock (_gate)
        {
            _fences.Claim(projection);
            _checkpoints[projection] = position;
        }

        return Task.CompletedTask;
    }

    public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            _fences.Claim(projection);
            return Task.FromResult<long?>(_checkpoints.TryGetValue(projection, out var p) ? p : null);
        }
    }

    public Task ResetAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            _fences.Claim(projection);
            _docs.Clear();
            _checkpoints.Remove(projection);
        }

        return Task.CompletedTask;
    }
}
