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
links:
  - API errors | area:accounts/errors
  - Decision: SLO burn alerts | decision:slo
---
Every write takes an `Idempotency-Key`, so a client can repeat a call after a timeout and get the same result.

Each caller has a rate limit: 600 calls in 60 seconds overall and 120 writes in 60 seconds. Beyond it the answer is 429 `rate_limited` with `Retry-After`. On top of that, in the local stack Accounts and Transfers give each tenant a write quota shared by every caller and every replica, kept in Redis (the public demo does not turn it on): 3,000 writes per minute unless the tenant catalog sets another value. Beyond it the answer is 429 `tenant_quota_exceeded`, naming the tenant and its quota, and another tenant is not affected. When the write slots are all busy, a new write waits at most one second and then gets 503.

If Redis is down, the quota fails open: writes go ahead, still bounded by the per-caller limit and the write slots, and a metric counts every write decided without Redis. Money correctness never depended on Redis, so a cache outage does not stop payments. A service can be set to fail closed instead, with a 503.

The SLO is 99.5% availability and 95% of requests under 500 ms over 30 days. Alerts fire on burn rate: 14.4 times for a fast page, 6 and 3 times for slower ones. When Redis is down, reads fall back to MongoDB.
