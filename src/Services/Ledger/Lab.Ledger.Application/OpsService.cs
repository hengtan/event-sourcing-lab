using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

/// <summary>What a person does with the queue, and what the system does to it on its own.</summary>
public sealed class OpsService(IOpsStore queue, TimeProvider time)
{
    private const int Attempts = 5;

    /// <summary>Opens the item, or reopens it if it was closed, or leaves it alone if somebody is already on it. The same problem never opens twice.</summary>
    public async Task<(OpsItem Item, bool Opened)> DetectAsync(string tenantId, string kind, string subject, string detail, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var now = time.GetUtcNow();
            var existing = await queue.GetAsync(tenantId, OpsItem.IdFor(tenantId, kind, subject), ct);
            if (existing is null)
            {
                var fresh = OpsItem.Open(tenantId, kind, subject, detail, now);
                if (await queue.TryInsertAsync(fresh, ct))
                {
                    return (fresh, true);
                }

                continue;
            }

            if (existing.Status != OpsStatus.Resolved)
            {
                return (existing, false);
            }

            var reopened = existing.Reopen(detail, now);
            if (await queue.TryReplaceAsync(reopened, existing.Version, ct))
            {
                return (reopened, true);
            }
        }

        throw new InvalidOperationException("The ops queue stayed contended.");
    }

    public Task<Result<OpsItem>> AssignAsync(string tenantId, Guid id, string owner, string actor, CancellationToken ct) =>
        ChangeAsync(tenantId, id, (item, now) => item.Assign(owner, actor, now), ct);

    public Task<Result<OpsItem>> ResolveAsync(string tenantId, Guid id, string resolution, string actor, CancellationToken ct) =>
        ChangeAsync(tenantId, id, (item, now) => item.Resolve(resolution, actor, now), ct);

    /// <summary>Closes the items of that kind whose subject is no longer in <paramref name="stillDiverging"/>.</summary>
    public async Task<int> ConvergeAsync(string tenantId, IReadOnlySet<string> kinds, IReadOnlySet<string> stillDiverging, CancellationToken ct)
    {
        var closed = 0;
        foreach (var item in await queue.ListAsync(tenantId, null, ct))
        {
            if (item.Status == OpsStatus.Resolved || !kinds.Contains(item.Kind) || stillDiverging.Contains(item.Subject))
            {
                continue;
            }

            if (await queue.TryReplaceAsync(item.Converge(time.GetUtcNow()), item.Version, ct))
            {
                closed++;
            }
        }

        return closed;
    }

    /// <summary>Closes one item, if it is open: the outcome it was waiting for has arrived.</summary>
    public async Task<bool> ConvergeAsync(string tenantId, string kind, string subject, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var item = await queue.GetAsync(tenantId, OpsItem.IdFor(tenantId, kind, subject), ct);
            if (item is null || item.Status == OpsStatus.Resolved)
            {
                return false;
            }

            if (await queue.TryReplaceAsync(item.Converge(time.GetUtcNow()), item.Version, ct))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<OpsSummary> SummaryAsync(string tenantId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var items = await queue.ListAsync(tenantId, null, ct);
        return new OpsSummary(
            items.Count(i => i.Status == OpsStatus.Open), items.Count(i => i.Status == OpsStatus.InProgress), items.Count(i => i.IsOverdue(now)),
            items.Count(i => i.Status == OpsStatus.Resolved), items.Count(i => i.ClosedInTime));
    }

    private async Task<Result<OpsItem>> ChangeAsync(string tenantId, Guid id, Func<OpsItem, DateTimeOffset, Result<OpsItem>> change, CancellationToken ct)
    {
        var item = await queue.GetAsync(tenantId, id, ct);
        if (item is null)
        {
            return OpsErrors.NotFound;
        }

        var next = change(item, time.GetUtcNow());
        if (next.IsFailure)
        {
            return next.Error;
        }

        if (ReferenceEquals(next.Value, item))
        {
            return item;
        }

        return await queue.TryReplaceAsync(next.Value, item.Version, ct) ? next.Value : OpsErrors.Stale;
    }
}
