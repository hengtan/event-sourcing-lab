using Lab.Messaging;

namespace Lab.ServiceBus.Simulated;

public sealed record BusMessage(Guid MessageId, string Type, string Payload, string? Key, string? CorrelationId, string? TraceParent, string? Error = null);

public sealed record ReceivedMessage(string LockToken, BusMessage Message, int DeliveryCount, DateTimeOffset LockedUntil);

/// <param name="MaxDeliveryCount">How many times a message is handed out before it is dead-lettered. Azure's default is 10.</param>
/// <param name="LockDuration">How long a received message stays invisible to the others. Azure's default is 30 seconds.</param>
public sealed record SubscriptionSettings(int MaxDeliveryCount = 10, TimeSpan? LockDuration = null)
{
    public TimeSpan Lock => LockDuration ?? TimeSpan.FromSeconds(30);
}

public enum PublishOutcome
{
    Accepted,
    Duplicate,
}

public sealed record BusStats(int Topics, int Subscriptions, int Published, int Duplicates, int Delivered, int Completed, int Abandoned, int DeadLettered, int LocksExpired, int Active);

public sealed class UnknownEntityException(string message) : Exception(message);

public sealed class LockLostException(string message) : Exception(message);

/// <summary>
/// Azure Service Bus semantics, in memory: a topic fans out to its subscriptions, a message is received with a lock (peek-lock) and must be completed,
/// abandoned or dead-lettered, an expired lock hands the message out again, too many deliveries dead-letter it, a duplicate message id inside the window is
/// accepted and dropped, and a scheduled message stays invisible until its time. Dead letters are forwarded to the topic named by <see cref="BrokerNames.DeadLetterOf"/>.
/// </summary>
public sealed class ServiceBusEngine(TimeProvider time, TimeSpan? duplicateWindow = null)
{
    private sealed class Entry(BusMessage message, DateTimeOffset dueAt, long sequence)
    {
        public BusMessage Message { get; } = message;

        public DateTimeOffset DueAt { get; } = dueAt;

        public long Sequence { get; } = sequence;

        public int DeliveryCount { get; set; }

        public string? LockToken { get; set; }

        public DateTimeOffset LockedUntil { get; set; }
    }

    private sealed class SubscriptionState(SubscriptionSettings settings)
    {
        public SubscriptionSettings Settings { get; } = settings;

        public List<Entry> Entries { get; } = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, SubscriptionState>> _topics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Topic, string Subscription, Entry Entry)> _locks = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Topic, Guid Id), DateTimeOffset> _seen = [];
    private readonly Dictionary<string, List<BusMessage>> _log = new(StringComparer.Ordinal);
    private long _sequence;
    private int _published;
    private int _duplicates;
    private int _delivered;
    private int _completed;
    private int _abandoned;
    private int _deadLettered;
    private int _expired;

    private TimeSpan Window => duplicateWindow ?? TimeSpan.FromMinutes(10);

    public void EnsureTopic(string topic)
    {
        lock (_gate)
        {
            if (!_topics.ContainsKey(topic))
            {
                _topics[topic] = new Dictionary<string, SubscriptionState>(StringComparer.Ordinal);
                _log[topic] = [];
            }
        }
    }

    /// <summary>A subscription only receives what is published after it exists, like the real thing. Asking again keeps the settings it was created with.</summary>
    public void EnsureSubscription(string topic, string subscription, SubscriptionSettings? settings = null)
    {
        lock (_gate)
        {
            EnsureTopic(topic);
            _topics[topic].TryAdd(subscription, new SubscriptionState(settings ?? new SubscriptionSettings()));
        }
    }

    public PublishOutcome Publish(string topic, BusMessage message, DateTimeOffset? scheduledFor = null)
    {
        lock (_gate)
        {
            return PublishLocked(topic, message, scheduledFor);
        }
    }

    public ReceivedMessage? Receive(string topic, string subscription)
    {
        lock (_gate)
        {
            var state = Subscription(topic, subscription);
            var now = time.GetUtcNow();
            foreach (var entry in state.Entries.OrderBy(e => e.DueAt).ThenBy(e => e.Sequence).ToList())
            {
                if (entry.DueAt > now || (entry.LockToken is not null && entry.LockedUntil > now))
                {
                    continue;
                }

                if (entry.LockToken is not null)
                {
                    _locks.Remove(entry.LockToken);
                    entry.LockToken = null;
                    _expired++;
                    if (entry.DeliveryCount >= state.Settings.MaxDeliveryCount)
                    {
                        DeadLetterLocked(topic, state, entry, "MaxDeliveryCountExceeded");
                        continue;
                    }
                }

                entry.DeliveryCount++;
                entry.LockToken = Guid.NewGuid().ToString("N");
                entry.LockedUntil = now + state.Settings.Lock;
                _locks[entry.LockToken] = (topic, subscription, entry);
                _delivered++;
                return new ReceivedMessage(entry.LockToken, entry.Message, entry.DeliveryCount, entry.LockedUntil);
            }

            return null;
        }
    }

    public void Complete(string lockToken)
    {
        lock (_gate)
        {
            var (topic, subscription, entry) = Held(lockToken);
            Subscription(topic, subscription).Entries.Remove(entry);
            _locks.Remove(lockToken);
            _completed++;
        }
    }

    public void Abandon(string lockToken)
    {
        lock (_gate)
        {
            var (topic, subscription, entry) = Held(lockToken);
            _locks.Remove(lockToken);
            entry.LockToken = null;
            _abandoned++;
            var state = Subscription(topic, subscription);
            if (entry.DeliveryCount >= state.Settings.MaxDeliveryCount)
            {
                DeadLetterLocked(topic, state, entry, "MaxDeliveryCountExceeded");
            }
        }
    }

    public void DeadLetter(string lockToken, string reason)
    {
        lock (_gate)
        {
            var (topic, subscription, entry) = Held(lockToken);
            _locks.Remove(lockToken);
            entry.LockToken = null;
            DeadLetterLocked(topic, Subscription(topic, subscription), entry, reason);
        }
    }

    /// <summary>Every message the topic accepted, in order. Service Bus keeps no such log; the simulator does so a test can read what travelled.</summary>
    public IReadOnlyList<BusMessage> Published(string topic)
    {
        lock (_gate)
        {
            return _log.TryGetValue(topic, out var messages) ? [.. messages] : [];
        }
    }

    /// <summary>Drops every topic whose name starts with the prefix, with its subscriptions, messages and log. Real Service Bus has entity deletion too; tests use it to clean up.</summary>
    public int DeleteTopics(string prefix)
    {
        lock (_gate)
        {
            var doomed = _topics.Keys.Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var topic in doomed)
            {
                foreach (var state in _topics[topic].Values)
                {
                    foreach (var entry in state.Entries.Where(e => e.LockToken is not null))
                    {
                        _locks.Remove(entry.LockToken!);
                    }
                }

                _topics.Remove(topic);
                _log.Remove(topic);
            }

            foreach (var key in _seen.Keys.Where(k => k.Topic.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _seen.Remove(key);
            }

            return doomed.Count;
        }
    }

    public BusStats Stats()
    {
        lock (_gate)
        {
            return new BusStats(
                _topics.Count, _topics.Values.Sum(s => s.Count), _published, _duplicates, _delivered, _completed, _abandoned, _deadLettered, _expired,
                _topics.Values.SelectMany(s => s.Values).Sum(s => s.Entries.Count));
        }
    }

    private PublishOutcome PublishLocked(string topic, BusMessage message, DateTimeOffset? scheduledFor)
    {
        if (!_topics.TryGetValue(topic, out var subscriptions))
        {
            throw new UnknownEntityException($"Topic '{topic}' does not exist.");
        }

        var now = time.GetUtcNow();
        if (_seen.TryGetValue((topic, message.MessageId), out var firstSeen) && now - firstSeen < Window)
        {
            _duplicates++;
            return PublishOutcome.Duplicate;
        }

        _seen[(topic, message.MessageId)] = now;
        _log[topic].Add(message);
        _published++;
        foreach (var state in subscriptions.Values)
        {
            state.Entries.Add(new Entry(message, scheduledFor ?? now, ++_sequence));
        }

        return PublishOutcome.Accepted;
    }

    private void DeadLetterLocked(string topic, SubscriptionState state, Entry entry, string reason)
    {
        state.Entries.Remove(entry);
        _deadLettered++;
        var target = BrokerNames.DeadLetterOf(topic);
        if (_topics.ContainsKey(target))
        {
            PublishLocked(target, entry.Message with { Error = reason }, null);
        }
    }

    private (string Topic, string Subscription, Entry Entry) Held(string lockToken)
    {
        if (!_locks.TryGetValue(lockToken, out var held) || held.Entry.LockToken != lockToken || held.Entry.LockedUntil <= time.GetUtcNow())
        {
            throw new LockLostException("The lock on that message is gone: it expired or was already settled.");
        }

        return held;
    }

    private SubscriptionState Subscription(string topic, string subscription) =>
        _topics.TryGetValue(topic, out var subscriptions) && subscriptions.TryGetValue(subscription, out var state)
            ? state
            : throw new UnknownEntityException($"Subscription '{subscription}' of topic '{topic}' does not exist.");
}
