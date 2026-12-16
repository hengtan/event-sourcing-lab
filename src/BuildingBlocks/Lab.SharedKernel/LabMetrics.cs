using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Lab.SharedKernel;

/// <summary>
/// The business signals of an asynchronous system, the ones that fail silently: a request returns 202 and nothing looks broken
/// while rows pile up in an outbox, a message sits in a dead letter or a saga waits for a person. All come from one meter, so one
/// registration exports them all.
/// </summary>
public static class LabMetrics
{
    public const string MeterName = "Lab";

    public static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Relayed = Meter.CreateCounter<long>("lab.outbox.relayed", description: "Outbox rows handed to the broker.");
    private static readonly Counter<long> RelayErrors = Meter.CreateCounter<long>("lab.outbox.relay_errors", description: "Relay passes that failed and will be retried.");
    private static readonly Counter<long> Consumed = Meter.CreateCounter<long>("lab.messages.consumed", description: "Broker messages handled, by outcome.");
    private static readonly Counter<long> ConsumerRetries = Meter.CreateCounter<long>("lab.messages.retries", description: "Handler attempts that failed and were retried.");
    private static readonly Histogram<double> HandleDuration = Meter.CreateHistogram<double>("lab.message.duration", unit: "s", description: "Time to handle one broker message, retries included.");
    private static readonly Counter<long> SagaSteps = Meter.CreateCounter<long>("lab.saga.steps", description: "Saga steps and compensations executed, by outcome.");
    private static readonly Counter<long> SagaOutcomes = Meter.CreateCounter<long>("lab.saga.outcomes", description: "Sagas that reached a final status, including needs_attention.");
    private static readonly Counter<long> ProjectionApplied = Meter.CreateCounter<long>("lab.projection.applied", description: "Events applied to a read model.");
    private static readonly Histogram<double> ProjectionAge = Meter.CreateHistogram<double>("lab.projection.event_age", unit: "s", description: "Time between an event happening and its read model showing it.");
    private static readonly Counter<long> Reconciliations = Meter.CreateCounter<long>("lab.reconciliation.runs", description: "Reconciliation runs, by outcome.");
    private static readonly Counter<long> ReconciliationDivergences = Meter.CreateCounter<long>("lab.reconciliation.divergences", description: "Accounts whose journal disagreed with their balance.");
    private static readonly Counter<long> InternalDivergences = Meter.CreateCounter<long>("lab.ledger.internal_divergences", description: "Divergences between the ledger's book and its event streams found by a run of the internal reconciliation, by tenant, kind (JournalWithoutEvent, EventWithoutJournal, AmountMismatch, StateMismatch) and action (InGrace, Adopted, OpsItem).");
    private static readonly Counter<long> IdempotencyHits = Meter.CreateCounter<long>("lab.idempotency.hits", description: "Writes answered from the idempotency record instead of running again.");
    private static readonly Counter<long> Commands = Meter.CreateCounter<long>("lab.aggregate.commands", description: "Aggregate commands, by outcome.");
    private static readonly Counter<long> HotSweeps = Meter.CreateCounter<long>("lab.accounts.hot_sweeps", description: "Sweeps that moved money from the shards of a hot account into its primary balance.");
    private static readonly Counter<long> ConcurrencyRetries = Meter.CreateCounter<long>("lab.aggregate.concurrency_retries", description: "Commands retried after losing an expected-revision race.");
    private static readonly Counter<long> OutcomeUnknownRetries = Meter.CreateCounter<long>("lab.aggregate.outcome_unknown_retries", description: "Commands reloaded and decided again after an append whose outcome the event store never confirmed.");

    private static readonly Counter<long> RefreshAttempts = Meter.CreateCounter<long>("lab.identity.refresh", description: "Refresh token exchanges, by outcome (rotated, rejected, reused, denied). reused means a spent token came back and its whole family was revoked.");

    private static readonly Counter<long> EmailDeliveries = Meter.CreateCounter<long>("lab.identity.email", description: "Outgoing identity e-mails, by kind and outcome (sent, retried, failed, dropped).");

    private static readonly Counter<long> BffSessions = Meter.CreateCounter<long>("lab.bff.sessions", description: "BFF sessions, by event (created, ended) and reason. Active sessions are created minus ended.");
    private static readonly Counter<long> BffRefreshes = Meter.CreateCounter<long>("lab.bff.refresh", description: "Silent renewals inside the BFF, by outcome (renewed, joined, rejected, unavailable).");
    private static readonly Counter<long> BffCsrfRejections = Meter.CreateCounter<long>("lab.bff.csrf_rejections", description: "Unsafe requests refused by the BFF, by reason (header, origin).");
    private static readonly Histogram<double> BffUpstreamDuration = Meter.CreateHistogram<double>("lab.bff.upstream.duration", unit: "s", description: "Time from forwarding a request to the first byte of the answer, by service and status class.");
    private static readonly Counter<long> BffUpstreamFailures = Meter.CreateCounter<long>("lab.bff.upstream.failures", description: "Proxied calls that never got an answer, by service and reason (timeout, unreachable).");

    private static readonly Counter<long> ExternalOutcomesUnknown = Meter.CreateCounter<long>("lab.external.outcome_unknown", description: "Answers from a bank, provider or card network that could not be read as a definite outcome and were parked for a person, by source and reason (unavailable, unreadable_body, unknown_status, mismatched_body, unexpected_http, unknown_event, unapplied).");

    private static readonly Counter<long> HotCacheReads = Meter.CreateCounter<long>("lab.cache.reads", description: "Hot read cache lookups, by outcome (hit, miss, error, bypassed).");

    private static readonly Counter<long> TenantQuotaRejections = Meter.CreateCounter<long>("lab.tenant_quota.rejections", description: "Writes refused with 429 tenant_quota_exceeded because the tenant used its shared quota, by tenant.");
    private static readonly Counter<long> RateLimitRejections = Meter.CreateCounter<long>("lab.rate_limit.rejections", description: "Calls refused with 429 rate_limited by the per caller limit, by store (redis is the shared limit, local the per replica fallback).");
    private static readonly Counter<long> RateLimitStoreUnavailable = Meter.CreateCounter<long>("lab.rate_limit.store_unavailable", description: "Calls decided without the shared rate limit store (Redis down, slow or skipped by the breaker), by the route's mode (local falls back to the per replica limit, open lets the call through, closed answers 503).");
    private static readonly Counter<long> TenantQuotaStoreUnavailable = Meter.CreateCounter<long>("lab.tenant_quota.store_unavailable", description: "Writes decided without the shared quota store (Redis down, slow or skipped by the breaker), by mode (open lets the write through, closed answers 503).");

    private static readonly UpDownCounter<long> OpenStreams = Meter.CreateUpDownCounter<long>("lab.sse.open_streams", description: "Server-Sent Events streams open right now, by service, stream (account, transfer) and tenant. Goes up when the stream starts and down when it ends for any reason, client disconnect included.");
    private static readonly Histogram<double> StreamDelivery = Meter.CreateHistogram<double>("lab.sse.delivery_latency", unit: "s", description: "Time from the moment an event happened to the moment its frame was flushed on the wire, by service and stream. Only live frames are measured, never the current state sent when the stream opens.");

    private static readonly Histogram<double> LedgerJournalDuration = Meter.CreateHistogram<double>("lab.ledger.journal.duration", unit: "s", description: "Time of one call to a cell's journal store, by cell, operation (post, read) and outcome (posted, duplicate, refused, frozen, error).");
    private static readonly Counter<long> LedgerJournalErrors = Meter.CreateCounter<long>("lab.ledger.journal.errors", description: "Calls to a cell's journal store that failed with an exception (timeout, lock wait, unreachable database), by cell, operation and reason.");

    private static readonly Lock LagGate = new();
    private static readonly Dictionary<(string Group, string Topic), long> ConsumerLags = [];

    private static readonly Lock SagaWatchGate = new();
    private static readonly Dictionary<string, SagaWatch> SagaWatches = [];

    private static long _outboxPending;
    private static long _outboxOldestAgeMs;

    static LabMetrics()
    {
        Meter.CreateObservableGauge("lab.outbox.pending", () => Interlocked.Read(ref _outboxPending), description: "Outbox rows not yet published.");
        Meter.CreateObservableGauge("lab.outbox.oldest_age", () => Interlocked.Read(ref _outboxOldestAgeMs) / 1000.0, unit: "s", description: "Age of the oldest unpublished outbox row.");
        Meter.CreateObservableGauge("lab.saga.parked", () => ObserveSagaWatch(w => (long)w.Parked), description: "Sagas parked in NeedsAttention right now, by saga. It stays up while they wait, until a person resumes or compensates them.");
        Meter.CreateObservableGauge("lab.saga.unsettled", () => ObserveSagaWatch(w => (long)w.Unsettled), description: "Sagas holding unsettled work right now, by saga. For a transfer: money that left the source and has neither reached the destination nor come back.");
        Meter.CreateObservableGauge("lab.saga.unsettled_oldest_age", () => ObserveSagaWatch(w => w.OldestUnsettledAgeSeconds), unit: "s", description: "How long the oldest saga holding unsettled work has held it, by saga. Zero when none does.");
        Meter.CreateObservableGauge("lab.kafka.consumer_lag", ObserveConsumerLag, description: "Messages a consumer group has not committed yet, summed over the partitions of a topic (high watermark minus committed offset).");
    }

    private static IEnumerable<Measurement<long>> ObserveConsumerLag()
    {
        lock (LagGate)
        {
            return [.. ConsumerLags.Select(l => new Measurement<long>(l.Value, new TagList { { "group", l.Key.Group }, { "topic", l.Key.Topic } }))];
        }
    }

    private sealed record SagaWatch(int Parked, int Unsettled, double OldestUnsettledAgeSeconds);

    private static IEnumerable<Measurement<T>> ObserveSagaWatch<T>(Func<SagaWatch, T> value) where T : struct
    {
        lock (SagaWatchGate)
        {
            return [.. SagaWatches.Select(w => new Measurement<T>(value(w.Value), new TagList { { "saga", w.Key } }))];
        }
    }

    /// <summary>What a saga monitor last saw for one saga definition. The gauges report it until the next look, so a parked saga keeps them up.</summary>
    public static void SagaWatched(string saga, int parked, int unsettled, double oldestUnsettledAgeSeconds)
    {
        lock (SagaWatchGate)
        {
            SagaWatches[saga] = new SagaWatch(parked, unsettled, Math.Max(0, oldestUnsettledAgeSeconds));
        }
    }

    public static void ConsumerLag(string group, string topic, long lag)
    {
        lock (LagGate)
        {
            ConsumerLags[(group, topic)] = lag;
        }
    }

    public static void ConsumerLagForgotten(string group)
    {
        lock (LagGate)
        {
            foreach (var key in ConsumerLags.Keys.Where(k => k.Group == group).ToList())
            {
                ConsumerLags.Remove(key);
            }
        }
    }

    public static void RefreshAttempt(string outcome) => RefreshAttempts.Add(1, new TagList { { "outcome", outcome } });

    public static void EmailDelivery(string kind, string outcome) => EmailDeliveries.Add(1, new TagList { { "kind", kind }, { "outcome", outcome } });

    public static void BffSession(string evt, string reason) => BffSessions.Add(1, new TagList { { "event", evt }, { "reason", reason } });

    public static void BffRefresh(string outcome) => BffRefreshes.Add(1, new TagList { { "outcome", outcome } });

    public static void TenantQuotaRejected(string tenant) => TenantQuotaRejections.Add(1, new TagList { { "tenant", tenant } });

    public static void RateLimitRejected(string store) => RateLimitRejections.Add(1, new TagList { { "store", store } });

    public static void RateLimitUnavailable(string mode) => RateLimitStoreUnavailable.Add(1, new TagList { { "mode", mode } });

    public static void TenantQuotaUnavailable(string mode) => TenantQuotaStoreUnavailable.Add(1, new TagList { { "mode", mode } });

    public static void BffCsrfRejected(string reason) => BffCsrfRejections.Add(1, new TagList { { "reason", reason } });

    public static void BffUpstream(string service, int status, long startedAt) =>
        BffUpstreamDuration.Record(Stopwatch.GetElapsedTime(startedAt).TotalSeconds, new TagList { { "service", service }, { "status", $"{status / 100}xx" } });

    public static void BffUpstreamFailed(string service, string reason) => BffUpstreamFailures.Add(1, new TagList { { "service", service }, { "reason", reason } });

    public static void StreamOpened(string service, string stream, string tenant) =>
        OpenStreams.Add(1, new TagList { { "service", service }, { "stream", stream }, { "tenant", tenant } });

    public static void StreamClosed(string service, string stream, string tenant) =>
        OpenStreams.Add(-1, new TagList { { "service", service }, { "stream", stream }, { "tenant", tenant } });

    public static void StreamDelivered(string service, string stream, DateTimeOffset occurredAt, TimeProvider clock) =>
        StreamDelivery.Record(Math.Max(0, (clock.GetUtcNow() - occurredAt).TotalSeconds), new TagList { { "service", service }, { "stream", stream } });

    public static void LedgerJournal(string cell, string operation, string outcome, long startedAt) =>
        LedgerJournalDuration.Record(Stopwatch.GetElapsedTime(startedAt).TotalSeconds, new TagList { { "cell", cell }, { "operation", operation }, { "outcome", outcome } });

    public static void LedgerJournalFailed(string cell, string operation, string reason) =>
        LedgerJournalErrors.Add(1, new TagList { { "cell", cell }, { "operation", operation }, { "reason", reason } });

    public static void ExternalOutcomeUnknown(string source, string reason) =>
        ExternalOutcomesUnknown.Add(1, new TagList { { "source", source }, { "reason", reason } });

    public static void HotCacheRead(string outcome) => HotCacheReads.Add(1, new TagList { { "outcome", outcome } });

    public static void OutboxBacklog(long pending, double oldestAgeSeconds)
    {
        Interlocked.Exchange(ref _outboxPending, pending);
        Interlocked.Exchange(ref _outboxOldestAgeMs, (long)(oldestAgeSeconds * 1000));
    }

    public static void OutboxRelayed() => Relayed.Add(1);

    public static void OutboxRelayFailed() => RelayErrors.Add(1);

    public static void MessageHandled(string topic, string type, string outcome, long startedAt)
    {
        Consumed.Add(1, new TagList { { "topic", topic }, { "outcome", outcome } });
        HandleDuration.Record(Stopwatch.GetElapsedTime(startedAt).TotalSeconds, new TagList { { "topic", topic } });
    }

    public static void MessageRetried(string topic) => ConsumerRetries.Add(1, new TagList { { "topic", topic } });

    public static void SagaStep(string saga, string step, string outcome) =>
        SagaSteps.Add(1, new TagList { { "saga", saga }, { "step", step }, { "outcome", outcome } });

    public static void SagaFinished(string saga, string status) =>
        SagaOutcomes.Add(1, new TagList { { "saga", saga }, { "status", status } });

    public static void EventProjected(string projection, DateTimeOffset occurredAt, TimeProvider clock)
    {
        ProjectionApplied.Add(1, new TagList { { "projection", projection } });
        ProjectionAge.Record(Math.Max(0, (clock.GetUtcNow() - occurredAt).TotalSeconds), new TagList { { "projection", projection } });
    }

    public static void Reconciliation(bool healthy, int divergences)
    {
        Reconciliations.Add(1, new TagList { { "outcome", healthy ? "healthy" : "divergent" } });
        if (divergences > 0)
        {
            ReconciliationDivergences.Add(divergences);
        }
    }

    public static void InternalDivergence(string tenant, string kind, string action) =>
        InternalDivergences.Add(1, new TagList { { "tenant", tenant }, { "kind", kind }, { "action", action } });

    public static void IdempotencyHit(string command, string kind) =>
        IdempotencyHits.Add(1, new TagList { { "command", command }, { "kind", kind } });

    public static void CommandExecuted(string aggregate, string outcome) =>
        Commands.Add(1, new TagList { { "aggregate", aggregate }, { "outcome", outcome } });

    public static void ConcurrencyRetried(string aggregate) =>
        ConcurrencyRetries.Add(1, new TagList { { "aggregate", aggregate } });

    public static void AppendOutcomeUnknown(string aggregate) =>
        OutcomeUnknownRetries.Add(1, new TagList { { "aggregate", aggregate } });

    public static void HotAccountSwept(int shards) =>
        HotSweeps.Add(1, new TagList { { "shards", shards } });
}
