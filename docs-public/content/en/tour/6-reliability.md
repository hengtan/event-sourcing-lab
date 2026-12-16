---
title: Reliability
short: Reliability
lead: Retries are safe, overload is loud, and failure has a budget.
icon: rate-limiter
diagram: reliability-guardrails
sources:
  - docs/SLO.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/CARGA.md
  - docs/diagramas/fontes/reliability-guardrails.json
  - docs/GATEWAY.md
links:
  - API errors | area:accounts/errors
  - Decision: SLO burn alerts | decision:slo
---
Every write takes an `Idempotency-Key`, so a client that hits a timeout can repeat the call and get the same result. That holds even when the process dies between writing the money and recording the key, because the event or the aggregate carries an id derived from the key, and the retry finds the first attempt's effect instead of applying it again. A key belongs to the tenant and the caller that sent it, so nobody else's key can collide with yours.

Each caller has a rate limit of 600 calls in 60 seconds overall and 120 writes in 60 seconds. Past that limit, the API returns 429 `rate_limited` with `Retry-After`. In the local stack, Accounts and Transfers keep both limits in Redis, so the same caller spends one budget whichever replica it reaches. If Redis goes down, payments fall back to each replica's own limit, while creating a statement export returns 503 `rate_limit_unavailable` without doing anything. In the local stack, Accounts and Transfers also give each tenant a write quota that every caller and every replica share, kept in Redis (the public demo doesn't enable it). The quota is 3,000 writes per minute unless the tenant catalog sets another value, and past it the API returns 429 `tenant_quota_exceeded`, naming the tenant and its quota, without affecting any other tenant. When every write slot is busy, a new write waits at most one second and then fails with 503.

If Redis goes down, the quota fails open. Writes go ahead, still bounded by the per-caller limit and the write slots, and a metric counts every write decided without Redis. Money correctness never depended on Redis, so a cache outage doesn't stop payments. If you prefer, a service can be set to fail closed instead and return 503.

In the local stack you can also put two Accounts replicas behind an L7 gateway built with YARP (`make up-gateway`). It picks a replica per request by power of two choices, probes `/health/ready` every 2 seconds, and takes a replica out after three transport failures in a row. When a replica can't respond, reads and writes that carry an `Idempotency-Key` go to another one, while a write without a key gets a 502 and is never sent twice. On shutdown every process reports not ready, keeps serving for a few seconds, and then ends open event streams with an `end` event instead of cutting them. The public demo still runs one replica, without the gateway.

The SLO is 99.5% availability with 95% of requests under 500 ms over 30 days. Alerts fire on burn rate: 14.4 times for a fast page, and 6 and 3 times for the slower ones. While Redis is down, reads fall back to MongoDB.
