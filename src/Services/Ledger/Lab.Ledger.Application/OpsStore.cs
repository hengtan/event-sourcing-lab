using Lab.Ledger.Domain;

namespace Lab.Ledger.Application;

/// <summary>
/// Where the things a person has to look at are kept. Writes are compare-and-set on the version, so two operators (or an operator and
/// the reconciliation job) can never overwrite each other without knowing.
/// </summary>
public interface IOpsStore
{
    /// <summary>The item, only when it belongs to <paramref name="tenantId"/>; another tenant's item reads as missing.</summary>
    Task<OpsItem?> GetAsync(string tenantId, Guid id, CancellationToken ct);

    Task<IReadOnlyList<OpsItem>> ListAsync(string tenantId, OpsStatus? status, CancellationToken ct);

    /// <summary>False when an item with that id already exists.</summary>
    Task<bool> TryInsertAsync(OpsItem item, CancellationToken ct);

    /// <summary>False when the stored version is no longer the one the change was based on.</summary>
    Task<bool> TryReplaceAsync(OpsItem item, int expectedVersion, CancellationToken ct);
}

public sealed record OpsSummary(int Open, int InProgress, int Overdue, int Resolved, int ResolvedInTime);
