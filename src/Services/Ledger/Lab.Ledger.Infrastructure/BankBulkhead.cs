using Lab.Banking;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// Caps how many calls one bank provider may have in flight. A provider that hangs fills only its own slots and then refuses at once,
/// so it cannot hold the threads, sockets and time of the tenants routed to another bank.
/// </summary>
public sealed class BankBulkhead(string name, int maxConcurrency) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(maxConcurrency, maxConcurrency);

    public string Name { get; } = name;

    public int MaxConcurrency { get; } = maxConcurrency;

    public int InFlight => MaxConcurrency - _slots.CurrentCount;

    public async Task<T> RunAsync<T>(Func<Task<T>> call)
    {
        if (!_slots.Wait(0))
        {
            throw new BankUnavailableException($"Bank provider '{Name}' already has {MaxConcurrency} calls in flight. The call was refused, not queued.");
        }

        try
        {
            return await call();
        }
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose() => _slots.Dispose();
}

public sealed class BulkheadBankingProvider(IBankingProvider inner, BankBulkhead bulkhead) : IBankingProvider
{
    public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) =>
        bulkhead.RunAsync(() => inner.CreateTransferAsync(request, ct));

    public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) =>
        bulkhead.RunAsync(() => inner.GetTransferAsync(reference, ct));

    public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) =>
        bulkhead.RunAsync(() => inner.GetStatementAsync(ct));
}
