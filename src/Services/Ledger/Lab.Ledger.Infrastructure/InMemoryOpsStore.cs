using Lab.Ledger.Application;
using Lab.Ledger.Domain;

namespace Lab.Ledger.Infrastructure;

public sealed class InMemoryOpsStore : IOpsStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, OpsItem> _items = [];

    public Task<OpsItem?> GetAsync(string tenantId, Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_items.GetValueOrDefault(id) is { } item && item.TenantId == tenantId ? item : null);
        }
    }

    public Task<IReadOnlyList<OpsItem>> ListAsync(string tenantId, OpsStatus? status, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<OpsItem>>(
                [.. _items.Values.Where(i => i.TenantId == tenantId && (status is null || i.Status == status)).OrderBy(i => i.DueAt).ThenBy(i => i.Subject, StringComparer.Ordinal)]);
        }
    }

    public Task<bool> TryInsertAsync(OpsItem item, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_items.TryAdd(item.Id, item));
        }
    }

    public Task<bool> TryReplaceAsync(OpsItem item, int expectedVersion, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(item.Id, out var current) || current.Version != expectedVersion)
            {
                return Task.FromResult(false);
            }

            _items[item.Id] = item;
            return Task.FromResult(true);
        }
    }
}
