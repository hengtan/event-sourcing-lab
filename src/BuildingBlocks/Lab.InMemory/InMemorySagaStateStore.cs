using Lab.Sagas;

namespace Lab.InMemory;

public sealed class InMemorySagaStateStore : ISagaStateStore
{
    private readonly Dictionary<Guid, SagaInstance> _instances = [];
    private readonly Lock _gate = new();

    public Task<SagaInstance?> LoadAsync(Guid sagaId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_instances.GetValueOrDefault(sagaId));
        }
    }

    public Task<SagaInstance> SaveAsync(SagaInstance instance, CancellationToken ct)
    {
        lock (_gate)
        {
            var storedVersion = _instances.TryGetValue(instance.Id, out var stored) ? stored.Version : 0;
            if (storedVersion != instance.Version)
            {
                throw new SagaConcurrencyException(instance.Id);
            }

            var next = instance with { Version = instance.Version + 1 };
            _instances[instance.Id] = next;
            return Task.FromResult(next);
        }
    }

    public Task<IReadOnlyList<Guid>> ListOpenAsync(int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Guid>>([.. _instances.Values
                .Where(i => i.Status is SagaStatus.Running or SagaStatus.Compensating)
                .OrderBy(i => i.UpdatedAt)
                .Take(limit)
                .Select(i => i.Id)]);
        }
    }

    public Task<int> CountOpenAsync(string? tenantId, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            var open = _instances.Values
                .Where(i => i.Status is SagaStatus.Running or SagaStatus.Compensating)
                .Count(i => tenantId is null || TenantOf(i.ContextJson) == tenantId);
            return Task.FromResult(Math.Min(open, limit));
        }
    }

    private static string? TenantOf(string contextJson)
    {
        using var document = System.Text.Json.JsonDocument.Parse(contextJson);
        return document.RootElement.TryGetProperty("TenantId", out var tenant) ? tenant.GetString() : null;
    }
}
