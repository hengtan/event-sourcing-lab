using Microsoft.Extensions.Configuration;

namespace Lab.Transfers.Host;

public sealed record WaitingRoomSettings(
    bool Enabled, int BatchSize, TimeSpan ReleaseInterval, TimeSpan SubmitWindow, TimeSpan MaxWait, TimeSpan IdleTimeout, int MaxQueued, int PollSeconds)
{
    public static WaitingRoomSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection("Transfers:WaitingRoom");
        var settings = new WaitingRoomSettings(
            section.GetValue("Enabled", false),
            section.GetValue("BatchSize", 50),
            TimeSpan.FromMilliseconds(section.GetValue("ReleaseIntervalMs", 1000)),
            TimeSpan.FromSeconds(section.GetValue("SubmitWindowSeconds", 60)),
            TimeSpan.FromSeconds(section.GetValue("MaxWaitSeconds", 1800)),
            TimeSpan.FromSeconds(section.GetValue("IdleSeconds", 30)),
            section.GetValue("MaxQueued", 5000),
            section.GetValue("PollSeconds", 2));
        if (settings.BatchSize < 1 || settings.ReleaseInterval < TimeSpan.FromMilliseconds(10) || settings.SubmitWindow < TimeSpan.FromSeconds(5)
            || settings.MaxWait <= settings.SubmitWindow || settings.IdleTimeout < TimeSpan.FromSeconds(settings.PollSeconds * 2)
            || settings.MaxQueued < 1 || settings.PollSeconds < 1)
        {
            throw new InvalidOperationException(
                "Transfers:WaitingRoom needs BatchSize >= 1, ReleaseIntervalMs >= 10, SubmitWindowSeconds >= 5, MaxWaitSeconds > SubmitWindowSeconds, IdleSeconds >= 2 x PollSeconds, MaxQueued >= 1 and PollSeconds >= 1.");
        }

        return settings;
    }
}

public enum TicketState
{
    Waiting,
    Released,
    Admitted,
}

public sealed record TicketView(
    Guid Id, TicketState State, int Position, int Queued, TimeSpan EstimatedWait, DateTimeOffset ExpiresAt, DateTimeOffset? SubmitBefore);

public enum ClaimOutcome
{
    Admit,
    StillWaiting,
    Gone,
    Mismatch,
}

public sealed record Claim(ClaimOutcome Outcome, TicketView? Ticket);

/// <summary>
/// The queue in front of transfer admission, kept in this process. Tickets are ordered by weighted fair queuing: each one gets a virtual
/// finish time of max(virtual clock, the tenant's last finish) plus a cost inversely proportional to the tenant weight, so a tenant that
/// sends a burst lines up behind itself while a tenant that arrives later is placed near the front. Releasing hands out reserved slots
/// in that order, in batches, and a released ticket has a short window to be used before its slot returns.
/// </summary>
public sealed class WaitingRoom(WaitingRoomSettings settings, TimeProvider time) : IWaitingRoom
{
    public const long CostScale = 1_000_000;

    private readonly Lock _gate = new();
    private readonly SortedSet<Entry> _queue = new(EntryOrder.Instance);
    private readonly Dictionary<Guid, Ticket> _tickets = [];
    private readonly Dictionary<(string Tenant, string Customer, Guid TransferId), Guid> _byKey = [];
    private readonly Dictionary<string, long> _lastFinish = new(StringComparer.Ordinal);
    private readonly Queue<(DateTimeOffset At, int Count)> _recentReleases = new();
    private Dictionary<Guid, int> _ranks = [];
    private bool _ranksDirty;
    private long _virtualClock;
    private long _sequence;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    private static readonly TimeSpan SweepEvery = TimeSpan.FromMilliseconds(200);

    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>Puts the caller in line, or returns the ticket it already holds for this transfer. Null when the room is full.</summary>
    public TicketView? Join(string tenant, string customer, Guid transferId, long weight)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Sweep(now);
            if (_byKey.TryGetValue((tenant, customer, transferId), out var held) && Live(held, now) is { } existing)
            {
                existing.LastSeen = now;
                return View(existing, now);
            }

            if (_queue.Count >= settings.MaxQueued)
            {
                return null;
            }

            var start = Math.Max(_virtualClock, _lastFinish.GetValueOrDefault(tenant));
            var finish = start + Math.Max(1, CostScale / Math.Max(1, weight));
            _lastFinish[tenant] = finish;
            var id = Guid.NewGuid();
            var ticket = new Ticket(id, tenant, customer, transferId, new Entry(finish, ++_sequence, id), now + settings.MaxWait) { LastSeen = now };
            _tickets[ticket.Id] = ticket;
            _byKey[(tenant, customer, transferId)] = ticket.Id;
            _queue.Add(ticket.Entry);
            _ranksDirty = true;
            return View(ticket, now);
        }
    }

    /// <summary>Reads a ticket and counts the read as a sign of life. Null when the ticket expired, went idle or never existed.</summary>
    public TicketView? Find(Guid ticketId, string tenant, string customer)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Sweep(now);
            if (Live(ticketId, now) is not { } ticket || ticket.Tenant != tenant || ticket.Customer != customer)
            {
                return null;
            }

            ticket.LastSeen = now;
            return View(ticket, now);
        }
    }

    public Guid? HeldFor(string tenant, string customer, Guid transferId)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Sweep(now);
            return _byKey.TryGetValue((tenant, customer, transferId), out var id) && Live(id, now) is not null ? id : null;
        }
    }

    /// <summary>
    /// Turns a released ticket into an admitted transfer. The ticket is bound to the tenant, the customer and the transfer id it was issued for,
    /// so it admits exactly that transfer; repeating the same transfer id admits it again, which the saga store answers with the original transfer.
    /// </summary>
    public Claim TryClaim(Guid ticketId, string tenant, string customer, Guid transferId)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Sweep(now);
            if (Live(ticketId, now) is not { } ticket)
            {
                return new Claim(ClaimOutcome.Gone, null);
            }

            if (ticket.Tenant != tenant || ticket.Customer != customer || ticket.TransferId != transferId)
            {
                return new Claim(ClaimOutcome.Mismatch, null);
            }

            ticket.LastSeen = now;
            switch (ticket.State)
            {
                case TicketState.Waiting:
                    return new Claim(ClaimOutcome.StillWaiting, View(ticket, now));
                case TicketState.Released:
                    ticket.State = TicketState.Admitted;
                    ticket.SubmitBefore = null;
                    return new Claim(ClaimOutcome.Admit, View(ticket, now));
                default:
                    return new Claim(ClaimOutcome.Admit, View(ticket, now));
            }
        }
    }

    /// <summary>Slots handed out to released tickets that were not used yet, in total and for one tenant. Admission counts them as taken.</summary>
    public (int Global, int Tenant) Reserved(string tenant)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Sweep(now, force: true);
            var global = 0;
            var own = 0;
            foreach (var ticket in _tickets.Values.Where(t => t.State == TicketState.Released))
            {
                global++;
                own += ticket.Tenant == tenant ? 1 : 0;
            }

            return (global, own);
        }
    }

    public IReadOnlyList<string> WaitingTenants()
    {
        lock (_gate)
        {
            Sweep(time.GetUtcNow(), force: true);
            return [.. _queue.Select(e => _tickets[e.Id].Tenant).Distinct(StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// Releases up to budget tickets in fair order. A tenant with no free slot of its own is skipped and keeps its place, so it never blocks
    /// the tenants behind it. Returns the released ticket ids in release order.
    /// </summary>
    public IReadOnlyList<Guid> Release(int budget, IReadOnlyDictionary<string, int> tenantFree)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Sweep(now, force: true);
            var free = new Dictionary<string, int>(tenantFree, StringComparer.Ordinal);
            var released = new List<Guid>();
            foreach (var entry in _queue)
            {
                if (released.Count >= budget)
                {
                    break;
                }

                var ticket = _tickets[entry.Id];
                if (free.TryGetValue(ticket.Tenant, out var left) && left <= 0)
                {
                    continue;
                }

                if (free.ContainsKey(ticket.Tenant))
                {
                    free[ticket.Tenant] = left - 1;
                }

                released.Add(entry.Id);
            }

            foreach (var id in released)
            {
                var ticket = _tickets[id];
                _queue.Remove(ticket.Entry);
                ticket.State = TicketState.Released;
                ticket.SubmitBefore = now + settings.SubmitWindow;
                _virtualClock = Math.Max(_virtualClock, ticket.Entry.Finish);
            }

            if (released.Count > 0)
            {
                _recentReleases.Enqueue((now, released.Count));
                _ranksDirty = true;
            }

            return released;
        }
    }

    public IReadOnlyList<Guid> Release(int batch, int globalFree, IReadOnlyDictionary<string, int> tenantFree)
    {
        lock (_gate)
        {
            Sweep(time.GetUtcNow(), force: true);
            var reserved = _tickets.Values.Where(t => t.State == TicketState.Released).ToList();
            var budget = Math.Min(batch, globalFree - reserved.Count);
            if (budget <= 0)
            {
                return [];
            }

            var free = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tenant in _queue.Select(e => _tickets[e.Id].Tenant).Distinct(StringComparer.Ordinal))
            {
                free[tenant] = tenantFree.TryGetValue(tenant, out var left) ? left - reserved.Count(t => t.Tenant == tenant) : 0;
            }

            return Release(budget, free);
        }
    }

    Task<int> IWaitingRoom.WaitingAsync(CancellationToken ct) => Task.FromResult(Waiting);

    Task<TicketView?> IWaitingRoom.JoinAsync(string tenant, string customer, Guid transferId, long weight, CancellationToken ct) =>
        Task.FromResult(Join(tenant, customer, transferId, weight));

    Task<TicketView?> IWaitingRoom.FindAsync(Guid ticketId, string tenant, string customer, CancellationToken ct) =>
        Task.FromResult(Find(ticketId, tenant, customer));

    Task<Guid?> IWaitingRoom.HeldForAsync(string tenant, string customer, Guid transferId, CancellationToken ct) =>
        Task.FromResult(HeldFor(tenant, customer, transferId));

    Task<Claim> IWaitingRoom.TryClaimAsync(Guid ticketId, string tenant, string customer, Guid transferId, CancellationToken ct) =>
        Task.FromResult(TryClaim(ticketId, tenant, customer, transferId));

    Task<(int Global, int Tenant)> IWaitingRoom.ReservedAsync(string tenant, CancellationToken ct) => Task.FromResult(Reserved(tenant));

    Task<IReadOnlyList<string>> IWaitingRoom.WaitingTenantsAsync(CancellationToken ct) => Task.FromResult(WaitingTenants());

    Task<IReadOnlyList<Guid>> IWaitingRoom.ReleaseAsync(int batch, int globalFree, IReadOnlyDictionary<string, int> tenantFree, CancellationToken ct) =>
        Task.FromResult(Release(batch, globalFree, tenantFree));

    private void Drop(Ticket ticket)
    {
        _tickets.Remove(ticket.Id);
        _byKey.Remove((ticket.Tenant, ticket.Customer, ticket.TransferId));
        if (_queue.Remove(ticket.Entry))
        {
            _ranksDirty = true;
        }
    }

    private Ticket? Live(Guid id, DateTimeOffset now)
    {
        if (!_tickets.TryGetValue(id, out var ticket))
        {
            return null;
        }

        if (IsDead(ticket, now))
        {
            Drop(ticket);
            return null;
        }

        return ticket;
    }

    private bool IsDead(Ticket ticket, DateTimeOffset now) => ticket.State switch
    {
        TicketState.Waiting => now - ticket.LastSeen > settings.IdleTimeout || now > ticket.ExpiresAt - settings.SubmitWindow,
        TicketState.Released => now > ticket.SubmitBefore,
        _ => now > ticket.ExpiresAt,
    };

    private void Sweep(DateTimeOffset now, bool force = false)
    {
        if (!force && now - _lastSweep < SweepEvery)
        {
            return;
        }

        _lastSweep = now;
        foreach (var ticket in _tickets.Values.Where(t => IsDead(t, now)).ToList())
        {
            Drop(ticket);
        }

        while (_recentReleases.TryPeek(out var oldest) && now - oldest.At > TimeSpan.FromMinutes(1))
        {
            _recentReleases.Dequeue();
        }
    }

    private TicketView View(Ticket ticket, DateTimeOffset now)
    {
        if (ticket.State != TicketState.Waiting)
        {
            return new TicketView(ticket.Id, ticket.State, 0, _queue.Count, TimeSpan.Zero, ticket.ExpiresAt, ticket.SubmitBefore);
        }

        if (_ranksDirty || !_ranks.ContainsKey(ticket.Id))
        {
            var ranks = new Dictionary<Guid, int>(_queue.Count);
            var rank = 0;
            foreach (var entry in _queue)
            {
                ranks[entry.Id] = ++rank;
            }

            _ranks = ranks;
            _ranksDirty = false;
        }

        var position = _ranks[ticket.Id];
        return new TicketView(ticket.Id, ticket.State, position, _queue.Count, EstimatedWait(position, now), ticket.ExpiresAt, null);
    }

    private TimeSpan EstimatedWait(int position, DateTimeOffset now) =>
        WaitEstimate.For(position, _recentReleases.Sum(r => r.Count), _recentReleases.TryPeek(out var oldest) ? oldest.At : null, now, settings);

    private readonly record struct Entry(long Finish, long Sequence, Guid Id);

    private sealed class EntryOrder : IComparer<Entry>
    {
        public static readonly EntryOrder Instance = new();

        public int Compare(Entry x, Entry y)
        {
            var byFinish = x.Finish.CompareTo(y.Finish);
            return byFinish != 0 ? byFinish : x.Sequence.CompareTo(y.Sequence);
        }
    }

    private sealed class Ticket(Guid id, string tenant, string customer, Guid transferId, Entry entry, DateTimeOffset expiresAt)
    {
        public Guid Id { get; } = id;
        public string Tenant { get; } = tenant;
        public string Customer { get; } = customer;
        public Guid TransferId { get; } = transferId;
        public Entry Entry { get; } = entry;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public TicketState State { get; set; } = TicketState.Waiting;
        public DateTimeOffset LastSeen { get; set; }
        public DateTimeOffset? SubmitBefore { get; set; }
    }
}
