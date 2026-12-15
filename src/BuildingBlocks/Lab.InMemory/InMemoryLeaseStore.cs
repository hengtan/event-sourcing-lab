using Lab.Projections;

namespace Lab.InMemory;

/// <summary>Leases for one process, judged by the given clock. Several electors in the same process share it to stand in for replicas.</summary>
public sealed class InMemoryLeaseStore(TimeProvider time) : ILeaseStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _leases = [];

    private sealed record Entry(string Holder, long Token, DateTimeOffset ExpiresAt);

    public Task<LeaseGrant?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            _leases.TryGetValue(resource, out var current);
            if (current is not null && current.ExpiresAt > now)
            {
                return Task.FromResult<LeaseGrant?>(null);
            }

            var token = (current?.Token ?? 0) + 1;
            _leases[resource] = new Entry(holder, token, now + ttl);
            return Task.FromResult<LeaseGrant?>(new LeaseGrant(resource, holder, token));
        }
    }

    public Task<bool> RenewAsync(LeaseGrant grant, TimeSpan ttl, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (!_leases.TryGetValue(grant.Resource, out var current) || current.Holder != grant.Holder || current.Token != grant.Token || current.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            _leases[grant.Resource] = current with { ExpiresAt = now + ttl };
            return Task.FromResult(true);
        }
    }

    public Task ReleaseAsync(LeaseGrant grant, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_leases.TryGetValue(grant.Resource, out var current) && current.Holder == grant.Holder && current.Token == grant.Token)
            {
                _leases[grant.Resource] = current with { ExpiresAt = time.GetUtcNow() };
            }
        }

        return Task.CompletedTask;
    }
}
