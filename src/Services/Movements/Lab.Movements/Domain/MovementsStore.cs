using System.Globalization;

namespace Lab.Movements.Domain;

/// <summary>
/// The Movements context's own store. Imports and write-backs are upserts keyed by the legacy identifiers, so running an import
/// twice, or importing a transfer the write-back already recorded, changes nothing. Every read and write is scoped by tenant.
/// </summary>
public sealed class MovementsStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Tenant, string Account), Account> _accounts = [];
    private readonly Dictionary<(string Tenant, long Sequence), Movement> _movements = [];
    private readonly Dictionary<(string Tenant, string Id), Transfer> _transfers = [];

    public void Upsert(IEnumerable<Account> accounts, IEnumerable<Movement> movements, IEnumerable<Transfer> transfers)
    {
        lock (_gate)
        {
            foreach (var account in accounts)
            {
                _accounts[(account.TenantId, account.AccountId)] = account;
            }

            foreach (var movement in movements)
            {
                _movements[(movement.TenantId, movement.Sequence)] = movement;
            }

            foreach (var transfer in transfers)
            {
                _transfers[(transfer.TenantId, transfer.TransferId)] = transfer;
            }
        }
    }

    public bool HasAccount(string tenant, string accountId)
    {
        lock (_gate)
        {
            return _accounts.ContainsKey((tenant, accountId));
        }
    }

    public IReadOnlyList<Movement> Movements(string tenant, string accountId)
    {
        lock (_gate)
        {
            return _movements.Values.Where(m => m.TenantId == tenant && m.AccountId == accountId).OrderBy(m => m.Sequence).ToList();
        }
    }

    public IReadOnlyList<Transfer> Transfers(string tenant, string accountId)
    {
        lock (_gate)
        {
            return _transfers.Values.Where(t => t.TenantId == tenant && (t.From == accountId || t.To == accountId))
                .OrderBy(t => t.TransferId, StringComparer.Ordinal).ToList();
        }
    }

    public Transfer? ByKey(string tenant, string idempotencyKey)
    {
        lock (_gate)
        {
            return _transfers.Values.FirstOrDefault(t => t.TenantId == tenant && t.IdempotencyKey == idempotencyKey);
        }
    }

    public static long Balance(IEnumerable<Movement> movements) => movements.Sum(m => m.AmountMinor);

    /// <summary>
    /// Moves money with no legacy behind it, once the seam is retired. Sequence numbers and transfer ids continue the ranges the
    /// import brought in, so an id the clients already saw is never handed out again. Retiring a seam assumes every tenant was imported first.
    /// </summary>
    public TransferResult Transfer(string tenant, string from, string to, long amountMinor, string description, string idempotencyKey, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amountMinor);
        lock (_gate)
        {
            var existing = _transfers.Values.FirstOrDefault(t => t.TenantId == tenant && t.IdempotencyKey == idempotencyKey);
            if (existing is not null)
            {
                return existing.From == from && existing.To == to && existing.AmountMinor == amountMinor
                    ? new TransferResult(TransferOutcome.Replayed, existing)
                    : new TransferResult(TransferOutcome.KeyReused, null);
            }

            if (!_accounts.ContainsKey((tenant, from)) || !_accounts.ContainsKey((tenant, to)))
            {
                return new TransferResult(TransferOutcome.AccountMissing, null);
            }

            if (Balance(_movements.Values.Where(m => m.TenantId == tenant && m.AccountId == from)) < amountMinor)
            {
                return new TransferResult(TransferOutcome.InsufficientFunds, null);
            }

            var next = _transfers.Count == 0 ? 1 : _transfers.Keys.Max(k => TransferNumber(k.Id)) + 1;
            var id = string.Create(CultureInfo.InvariantCulture, $"TR{next:D8}");
            var sequence = _movements.Count == 0 ? 1 : _movements.Keys.Max(k => k.Sequence) + 1;
            var transfer = new Transfer(id, tenant, from, to, amountMinor, now, idempotencyKey);
            _transfers[(tenant, id)] = transfer;
            _movements[(tenant, sequence)] = new Movement(sequence, tenant, from, now, -amountMinor, description, id);
            _movements[(tenant, sequence + 1)] = new Movement(sequence + 1, tenant, to, now, amountMinor, description, id);
            return new TransferResult(TransferOutcome.Created, transfer);
        }
    }

    private static long TransferNumber(string id) =>
        id.StartsWith("TR", StringComparison.Ordinal) && long.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
