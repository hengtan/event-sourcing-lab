using System.Collections.Concurrent;
using Lab.Messaging;

namespace Lab.InMemory;

public sealed class InMemoryOutboxStore : IOutboxStore
{
    private readonly ConcurrentDictionary<Guid, (OutboxMessage Message, bool Published)> _messages = new();

    public Task AddAsync(OutboxMessage message, CancellationToken ct)
    {
        _messages[message.Id] = (message, false);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OutboxMessage>> FetchPendingAsync(int batchSize, CancellationToken ct)
    {
        IReadOnlyList<OutboxMessage> pending = _messages.Values
            .Where(m => !m.Published)
            .Select(m => m.Message)
            .OrderBy(m => m.CreatedAt)
            .Take(batchSize)
            .ToList();
        return Task.FromResult(pending);
    }

    public Task MarkPublishedAsync(Guid id, CancellationToken ct)
    {
        _messages.AddOrUpdate(id, _ => throw new KeyNotFoundException(), (_, current) => (current.Message, true));
        return Task.CompletedTask;
    }
}

public sealed class InMemoryInbox : IInbox
{
    private readonly ConcurrentDictionary<(Guid MessageId, string Consumer), byte> _seen = new();

    public Task<bool> TryRegisterAsync(Guid messageId, string consumer, CancellationToken ct) =>
        Task.FromResult(_seen.TryAdd((messageId, consumer), 0));

    public Task ForgetAsync(Guid messageId, string consumer, CancellationToken ct)
    {
        _seen.TryRemove((messageId, consumer), out _);
        return Task.CompletedTask;
    }
}
