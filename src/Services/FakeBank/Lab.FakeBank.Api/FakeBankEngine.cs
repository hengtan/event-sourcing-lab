using Lab.Banking;

namespace Lab.FakeBank.Api;

public sealed record TransferRecord(string TransferId, BankTransferRequest Request, BankTransferStatus FinalStatus, DateTimeOffset SettlesAt);

public enum CreateKind
{
    Created,
    Replayed,
    Conflict,
    Rejected,
}

public sealed record CreateOutcome(CreateKind Kind, TransferRecord? Record = null, string? Code = null);

public sealed record QueuedEvent(long Sequence, BankEvent Event, DateTimeOffset ReleaseAt, int Attempts);

public sealed record BankStats(int Transfers, int Settled, int Failed, long SettledMinor, int Queued, int Delivered, int Duplicated, int Requests);

public interface IWebhookSink
{
    Task<bool> DeliverAsync(string body, string signature, CancellationToken ct);
}

/// <summary>
/// The whole fake bank. It keeps transfers by the caller's reference (so creating twice returns the same one), queues a webhook for each step,
/// and delivers them at least once, possibly twice, possibly out of order. Nothing here is real banking: it exists to prove our side copes.
/// </summary>
public sealed class FakeBankEngine(TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TransferRecord> _byReference = [];
    private readonly List<QueuedEvent> _queue = [];
    private Random _random = new(1);
    private long _sequence;
    private int _delivered;
    private int _duplicated;
    private int _requests;

    public ChaosSettings Chaos { get; private set; } = new();

    public void Configure(ChaosSettings settings)
    {
        lock (_gate)
        {
            Chaos = settings;
            _random = new Random(settings.Seed);
        }
    }

    public void CountRequest()
    {
        lock (_gate)
        {
            _requests++;
        }
    }

    public bool Roll(double rate)
    {
        lock (_gate)
        {
            return rate > 0 && _random.NextDouble() < rate;
        }
    }

    public CreateOutcome Create(BankTransferRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Reference) || request.AmountMinor <= 0 || string.IsNullOrWhiteSpace(request.Destination))
        {
            return new CreateOutcome(CreateKind.Rejected, Code: "bank.invalid_request");
        }

        if (request.Destination.StartsWith("closed", StringComparison.OrdinalIgnoreCase))
        {
            return new CreateOutcome(CreateKind.Rejected, Code: "bank.destination_closed");
        }

        lock (_gate)
        {
            if (_byReference.TryGetValue(request.Reference, out var existing))
            {
                return existing.Request == request
                    ? new CreateOutcome(CreateKind.Replayed, existing)
                    : new CreateOutcome(CreateKind.Conflict, Code: "bank.reference_reused");
            }

            var now = time.GetUtcNow();
            var status = Chaos.RejectRate > 0 && _random.NextDouble() < Chaos.RejectRate ? BankTransferStatus.Failed : BankTransferStatus.Settled;
            var record = new TransferRecord($"tr_{Guid.NewGuid():N}"[..19], request, status, now.AddMilliseconds(Chaos.SettleDelayMs));
            _byReference[request.Reference] = record;
            Enqueue(BankEventTypes.Created, record, now);
            Enqueue(status == BankTransferStatus.Settled ? BankEventTypes.Settled : BankEventTypes.Failed, record, record.SettlesAt);
            return new CreateOutcome(CreateKind.Created, record);
        }
    }

    public BankTransfer? Find(string reference)
    {
        lock (_gate)
        {
            return _byReference.TryGetValue(reference, out var record) ? Describe(record) : null;
        }
    }

    public BankTransfer Describe(TransferRecord record) =>
        new(record.TransferId, record.Request.Reference, time.GetUtcNow() >= record.SettlesAt ? record.FinalStatus : BankTransferStatus.Pending, record.Request.AmountMinor, record.Request.Currency);

    public BankStats Stats()
    {
        lock (_gate)
        {
            var records = _byReference.Values.ToList();
            return new BankStats(
                records.Count,
                records.Count(r => r.FinalStatus == BankTransferStatus.Settled),
                records.Count(r => r.FinalStatus == BankTransferStatus.Failed),
                records.Where(r => r.FinalStatus == BankTransferStatus.Settled).Sum(r => r.Request.AmountMinor),
                _queue.Count, _delivered, _duplicated, _requests);
        }
    }

    public IReadOnlyList<BankStatementLine> Statement()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            return [.. _byReference.Values
                .Where(r => r.FinalStatus == BankTransferStatus.Settled && now >= r.SettlesAt)
                .OrderBy(r => r.SettlesAt)
                .Select(r => new BankStatementLine(r.Request.Reference, r.TransferId, r.Request.AmountMinor, r.Request.Currency, r.SettlesAt))];
        }
    }

    public IReadOnlyList<TransferRecord> Transfers()
    {
        lock (_gate)
        {
            return [.. _byReference.Values];
        }
    }

    /// <summary>One delivery round. Releasable events go out (shuffled when chaos says so); a failed attempt keeps the event for the next round.</summary>
    public async Task<int> DrainAsync(IWebhookSink sink, Func<BankEvent, (string Body, string Signature)> sign, CancellationToken ct)
    {
        List<QueuedEvent> batch;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            batch = [.. _queue.Where(e => e.ReleaseAt <= now).OrderBy(e => e.Sequence)];
            if (batch.Count > 1 && Chaos.ReorderRate > 0 && _random.NextDouble() < Chaos.ReorderRate)
            {
                batch = [.. batch.OrderBy(_ => _random.Next())];
            }
        }

        var sent = 0;
        foreach (var queued in batch)
        {
            bool fail;
            bool twice;
            lock (_gate)
            {
                fail = Chaos.WebhookFailRate > 0 && _random.NextDouble() < Chaos.WebhookFailRate;
                twice = Chaos.DuplicateWebhookRate > 0 && _random.NextDouble() < Chaos.DuplicateWebhookRate;
            }

            if (fail)
            {
                Bump(queued);
                continue;
            }

            var (body, signature) = sign(queued.Event);
            if (!await sink.DeliverAsync(body, signature, ct))
            {
                Bump(queued);
                continue;
            }

            if (twice)
            {
                await sink.DeliverAsync(body, signature, ct);
            }

            lock (_gate)
            {
                _queue.RemoveAll(e => e.Sequence == queued.Sequence);
                _delivered += twice ? 2 : 1;
                _duplicated += twice ? 1 : 0;
            }

            sent++;
        }

        return sent;
    }

    private void Bump(QueuedEvent queued)
    {
        lock (_gate)
        {
            var index = _queue.FindIndex(e => e.Sequence == queued.Sequence);
            if (index >= 0)
            {
                _queue[index] = queued with { Attempts = queued.Attempts + 1 };
            }
        }
    }

    private void Enqueue(string type, TransferRecord record, DateTimeOffset releaseAt)
    {
        var sequence = ++_sequence;
        var evt = new BankEvent($"evt_{sequence:D8}", type, record.Request.Reference, record.TransferId, record.Request.AmountMinor, record.Request.Currency, releaseAt);
        _queue.Add(new QueuedEvent(sequence, evt, releaseAt, 0));
    }
}
