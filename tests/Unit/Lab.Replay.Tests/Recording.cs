using Lab.Banking;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Replay.Tests;

public sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed record RecordedEvent(StreamId Stream, long Revision, IDomainEvent Data, EventMetadata Metadata);

/// <summary>The in-memory store with a tap: every append that lands is kept in the order the store accepted it.</summary>
public sealed class RecordingEventStore(InMemoryEventStore inner) : IEventStore
{
    private readonly List<RecordedEvent> _log = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<RecordedEvent> Log
    {
        get
        {
            lock (_gate)
            {
                return [.. _log];
            }
        }
    }

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        lock (_gate)
        {
            var last = inner.AppendAsync(stream, expected, events, ct).GetAwaiter().GetResult();
            var first = last - events.Count + 1;
            _log.AddRange(events.Select((e, i) => new RecordedEvent(stream, first + i, e.Data, e.Metadata)));
            return Task.FromResult(last);
        }
    }
}

/// <summary>The in-memory book with a tap: every journal that was posted, in order. Duplicates and refusals are not kept, because the book did not take them.</summary>
public sealed class RecordingJournalStore(IJournalStore inner) : IJournalStore
{
    private readonly List<Journal> _posted = [];

    public IReadOnlyList<Journal> Posted => _posted;

    public async Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
    {
        var result = await inner.PostAsync(journal, ct);
        if (result.IsSuccess && result.Value == PostOutcome.Posted)
        {
            _posted.Add(journal);
        }

        return result;
    }

    public Task<long> BalanceAsync(string account, CancellationToken ct) => inner.BalanceAsync(account, ct);

    public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) => inner.JournalsAsync(account, ct);

    public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => inner.BalancesAsync(tenantId, ct);

    public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => inner.ByReferenceAsync(tenantId, reference, ct);
}

public enum BankMode
{
    Pending,
    SettleNow,
    Reject,
}

/// <summary>A bank whose answer the scenario chooses, the same double the ledger unit tests use.</summary>
public sealed class ScriptedBank : IBankingProvider
{
    private readonly Dictionary<string, BankTransfer> _byReference = [];

    public BankMode Mode { get; set; } = BankMode.Pending;

    public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct)
    {
        if (Mode == BankMode.Reject)
        {
            throw new BankRejectedException("bank.destination_closed", "closed");
        }

        if (!_byReference.TryGetValue(request.Reference, out var transfer))
        {
            transfer = new BankTransfer($"tr_{_byReference.Count + 1}", request.Reference,
                Mode == BankMode.SettleNow ? BankTransferStatus.Settled : BankTransferStatus.Pending, request.AmountMinor, request.Currency);
            _byReference[request.Reference] = transfer;
        }

        return Task.FromResult(transfer);
    }

    public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) => Task.FromResult(_byReference.GetValueOrDefault(reference));

    public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BankStatementLine>>([]);
}
