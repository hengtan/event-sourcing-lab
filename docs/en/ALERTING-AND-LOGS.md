# Alerts that reach someone, and logs in one place

Use this page to stop depending on someone watching the right screen at the right moment. Alerts now land on a webhook endpoint already routed, grouped and stripped of the noise another alert explains, and you can find a request's log by its correlation id without opening containers one by one. Everything runs in the Compose `observability` profile with no external service, and both paths have integration tests against the real containers.

Portuguese original: [../ALERTAS-E-LOGS.md](../ALERTAS-E-LOGS.md)

## What starts

```bash
make up-tracing
```

| Piece | Role | Where |
|---|---|---|
| Alertmanager 0.28 | Takes alerts from Prometheus, routes, groups and inhibits them | http://localhost:9094, `infra/observability/alertmanager.yml` |
| `Lab.AlertSink.Api` | Test webhook receiver that keeps every alert and the delivery it arrived in | http://localhost:5093/alerts |
| Loki 3.5 | Stores and indexes the logs, with 72 hours of retention | http://localhost:3110, `infra/observability/loki.yml` |
| Grafana Alloy 1.9 | Reads every container's output in the Compose project through the Docker socket and pushes it to Loki | `infra/observability/alloy.alloy` |
| Grafana | A provisioned `Loki` datasource that links each `TraceId` to Jaeger | http://localhost:3100, Explore tab |

Measured on this machine with the stack idle, Loki used about 120 MB of memory, Alloy 45 MB, Alertmanager 21 MB and the receiver 37 MB.

## Alerts: from Prometheus to the webhook

Prometheus evaluates the rules in `alerts.yml` and `slo.yml` and hands whatever fires to Alertmanager, which then does the following:

| Step | Rule | Why |
|---|---|---|
| Route | `severity="critical"` goes to `sink-page`; everything else, including an alert with no severity, falls through to `sink-ticket` | Only what needs someone now should wake someone up, and a mislabelled alert still lands somewhere |
| Grouping | `group_by: [alertname, job]`, a 5 s `group_wait`, a 30 s `group_interval` and a 4 h `repeat_interval` | Ten instances with the same problem become one notification instead of ten |
| Inhibition | `SLOAvailabilityFastBurn` mutes the slower burns for the same `job`, and `ServiceSilent` mutes `HighServerErrorRate` and the SLO alerts for the same `job` | A service that stopped sending metrics already explains the odd error rate, so paging for both is just noise |
| Resolution | `send_resolved: true` on both receivers | Whoever got the alert also learns that it ended |

The receiver answers `GET /alerts` with one row per alert. Each row carries the route (`page` or `ticket`), the receiver Alertmanager used, the `groupKey` and the delivery number, so two alerts that came in the same webhook call share a number, which is what lets a test prove grouping.

### An alert that stays on while money is stuck

`SagaNeedsAttention` used to count the sagas that parked in the last 5 minutes (`increase(lab_saga_outcomes_total{status="needs_attention"}[5m])`). A parked saga stayed parked, but the counter didn't go up again, so the alert resolved itself and told Alertmanager everything was fine. It now reads the `lab_saga_parked` gauge, which Transfers recomputes on every sweep of the attention queue, and stays on for as long as any saga is parked, until someone releases it and it finishes. Two replicas that see the same queue raise a single alert, because the rule takes the maximum by `job` and `saga`.

`MoneyInTransitTooLong` watches `lab_saga_unsettled_oldest_age_seconds`, the age of the oldest transfer whose debit has neither reached its destination nor come back, and fires once that age stays above 5 minutes for 1 minute. The age counts from when the saga started rather than from the debit, so it includes any wait in the admission queue before it: the number can run high, but it never falls short of how long the money has been out. A saga that settles within seconds raises nothing. Both alerts are critical, go to `sink-page` and point to `/ops/transfers/attention` and `/ops/transfers/in-transit` ([SAGA-VS-TEMPORAL.md](SAGA-VS-TEMPORAL.md)).

### Firing a synthetic alert by hand

Alertmanager takes alerts straight from its API, which lets you test a route without waiting for a real failure:

```bash
curl -s -H 'Content-Type: application/json' localhost:9094/api/v2/alerts -d '[{
  "labels": {"alertname": "LabSyntheticCritical", "job": "manual", "severity": "critical"},
  "annotations": {"summary": "manual test"}
}]'
sleep 6
curl -s localhost:5093/alerts
```

## Logs: from the container to a correlation id search

Every service used to write to the console in the default .NET format without its logging scopes, which means the correlation id never made it into the line. Two things changed in `Lab.Web`, which every HTTP service uses.

First, inside a container (the official image sets `DOTNET_RUNNING_IN_CONTAINER=true`) the console now writes one JSON object per line, with scopes and UTC timestamps. An explicit `Logging:Console:FormatterName` still wins, and a `dotnet run` on your machine keeps the readable format. Second, every request except the `/health` probes leaves one line in the `Lab.Web.Requests` category with the method, the route template, the status, the elapsed milliseconds and the correlation id, both in the message and in the scope.

The line uses the template (`/accounts/{id:guid}`) rather than the real path, so the account id stays out of the message. A request that matched no route shows up as `unmatched`, and an unhandled exception shows up as a 500.

```json
{"Timestamp":"2026-12-15T15:11:43.357Z","EventId":2001,"LogLevel":"Information","Category":"Lab.Web.Requests",
 "Message":"HTTP GET unmatched answered 404 in 3 ms (correlation manual-2)",
 "State":{"Method":"GET","Route":"unmatched","StatusCode":404,"ElapsedMs":3,"CorrelationId":"manual-2"},
 "Scopes":[{"TraceId":"1c9fda34...","SpanId":"551ee7d4..."},{"RequestPath":"/nothing"},{"CorrelationId":"manual-2"}]}
```

Alloy only discovers containers whose `com.docker.compose.project` label matches the lab (`LAB_COMPOSE_PROJECT`, `event-sourcing-lab` by default), so other projects on the same machine stay out of Loki. Each stream gets three labels, `project`, `service` and `container`, and the log level becomes the `level` label. The correlation id is deliberately not a label, because a label per request blows up Loki's index. You find it with a text filter or with the JSON parser, which Loki runs at query time.

### Searching

In Grafana, open Explore, pick `Loki` and try one of these queries:

```logql
{service=~".+"} |= "manual-2"
{service="identity"} | json | State_CorrelationId="manual-2"
{service=~".+", level="Error"}
```

The first finds the id in any line of any service, including lines that are not the request log, such as the Kafka consumer's, which opens the same scope. The second is exact because it compares the field. When you expand a line, the derived `TraceId` field turns into a link to the trace in Jaeger.

## Retention and cost

The lab keeps very little on purpose, so it pays to understand what that means before you copy the configuration.

- Loki keeps 72 hours on a local volume (`loki-data`). The compactor deletes anything older, queries cannot look back further than 72 hours, and logs that arrive more than 24 hours late are rejected.
- Ingestion is capped at 4 MB/s with an 8 MB burst per tenant. A service stuck in an error loop hits that cap, and Alloy starts retrying, which can delay every other service's logs.
- The cost of a log system grows with the volume you write, not with the number of services. Measured on Identity's logs, the per-request line came out between 1.0 and 1.25 KB of JSON, so 100 requests per second produce roughly 10 GB a day before compression. On a managed service that bills per GB ingested, that is the number that sets the bill, and it is also why the `/health` probes are left out.
- Labels are few and low-cardinality (project, service, container and level). Every new label combination becomes a separate stream in the index, so an account, order or correlation id should never become a label.
- Alertmanager keeps silences and its notification log on the container's disk, so restarting the container loses that state.

## What the tests prove

The tests live in `tests/Integration/Lab.Observability.IntegrationTests` and in the `Lab.Web` unit tests.

- Eight unit tests with 12 cases (`RequestLogTests`) start a real service on Kestrel and check that every request writes one line with the correlation id in the message, in the fields and in the scope; that the line carries the template and keeps the path's id out of the message; that without the header the id is the one the service sent back; that an exception becomes a 500; that `/health` writes nothing; and that only a container without an explicit formatter switches to JSON with scopes.
- An in-process receiver test checks that alerts from the same webhook call share a delivery number and that the next call gets the next one.
- Four tests against Alertmanager in a container fire synthetic alerts through the v2 API and read the receiver: the critical one reaches the `page` route with both instances in a single delivery; the warning and the alert without severity reach `ticket` in separate deliveries; `ServiceSilent` inhibits `HighServerErrorRate` for the same `job` but not for another `job`; and an alert that ends comes back as `resolved`. Each test uses its own `job`, so running them again does not mix up the results.
- Two tests against Loki and Alloy in containers send Identity a request with a fresh correlation id and find it in Loki, once by text and once by the JSON field, with the `service` label, the `Information` level, the `Lab.Web.Requests` category and a 32-character `TraceId` in the scope.
- Four rule tests in `infra/observability/tests/alerts_test.yml`, run by `make slo-test`, prove that `SagaNeedsAttention` is still on at 3 and at 45 minutes while the saga stays parked, even with the old counter flat, that it clears once the saga leaves the queue, that two replicas raise a single alert, and that `MoneyInTransitTooLong` hasn't fired yet at 6 minutes, fires at 8 and at 40 and resolves once the money arrives. Putting the old `increase(...[5m])` rule back fails those tests.
- `make slo-test`, which runs in CI, now also uses `amtool` to check that critical goes to `sink-page` while a warning and an alert without severity go to `sink-ticket`, validates the Loki configuration and parses the Alloy one.

The container tests skip themselves when ports 9094 and 5093, or 3110 and 5088, do not answer. To run them, start `make up-tracing` and Identity (`make up-services`), or point `OBSERVABILITY_PROBE_URL` at another lab HTTP service.

I also ran mutations. Removing the `ServiceSilent` inhibition rule and sending critical alerts to `sink-ticket` failed the two matching tests, grouping by `instance` as well failed the grouping test, and stopping Alloy failed both log tests.

The tests surfaced three details that also matter when you fire alerts by hand. A synthetic alert whose `startsAt` is older than `group_wait` is delivered at once without waiting for the rest of its group, and in one run that split the two instances into separate deliveries, so the tests send `startsAt` as the current time. The inhibitor learns about the source alert asynchronously, so the source has to reach the receiver before the target fires, which is the same order as a real outage. Finally, Alertmanager only sends `resolved` for an alert it already recorded as notified, and it records that right after the webhook call returns, so the test waits a moment before ending the alert.

## What is not proven yet

- Nobody actually gets woken up. The receiver is a test service that keeps what it got in memory; there is no email, chat or on-call system, and redelivery when the webhook fails was not exercised.
- The full path from a Prometheus rule was proven earlier, in the induced failure on the [SLO page](../SLO.md). The new tests go straight into Alertmanager, so they prove routing, grouping, inhibition and resolution, but not rule evaluation.
- The two parked saga alerts were proven with `promtool` on synthetic series, and the Transfers integration test checks what the sweep hands to the gauge (one parked saga, one with money in transit, an age above zero, and all zero after the resume), but nobody watched them fire in a running Prometheus fed by a real Transfers.
- The log test uses Identity. The other services go through the same `Lab.Web` and the same Alloy, but they were not queried in Loki one by one, and the workers that do not use `Lab.Web` did not get the per-request line.
- The ASP.NET Core scope includes `RequestPath` with the real path, which means the account id is out of the message but still in the JSON line. Nothing masks it today.
- The 72-hour retention and the ingestion cap were not exercised under volume; the cost figures above are arithmetic, not a load measurement.
- Loki runs as a single process on local disk. There is no replica, no object storage and no backup, so losing the volume loses the logs.
- Alloy needs the Docker socket, which gives it broad access to the host. That is fine for a local lab, but it was not designed for production or for the demo VPS, which still runs without Loki and without Alertmanager.
