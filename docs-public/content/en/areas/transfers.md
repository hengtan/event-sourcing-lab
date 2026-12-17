---
title: Transfers
lead: Moves money between two accounts through an orchestrated saga that can put itself right.
sources:
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/en/RECEIPT-CODES.md
  - docs-site/openapi-examples/transfers.json
  - src/Services/Transfers
  - docs/en/CONCURRENCY-AND-PARALLELISM.md
---
## Fundamentals

A transfer is accepted with 202 and finishes later. A saga runner debits the source, credits the destination and sends the notification, saving its state in Postgres after every step, so a restart picks up exactly where it stopped.

Every call to Accounts uses a key built from the saga id and the step, which means a repeated step cannot move money twice.

## Implementation guide

Start a transfer and then read it until its status is final. The response carries a correlation id that follows the saga across services.

Read the transfer id from the response, not from your key. The id is derived from your tenant, your identity and the `Idempotency-Key`, so your retry always lands on the same transfer, while another tenant or another customer who happens to send the same key gets an independent transfer and never sees yours. `GET /transfers/{id}` and its stream respond only to the caller that started the transfer, a service of the same tenant or a platform service; anyone else gets `404 transfer.not_found`, the same response as for an id that doesn't exist.

The response also carries `receiptCode`, a short code such as `TRF-8kQ2xzAb` that you can show on the receipt instead of the GUID. Each transfer gets exactly one, and a retry with the same `Idempotency-Key` gets the same one. The code comes from a per-tenant counter passed through a keyed permutation, so codes don't look sequential and don't reveal volume. `GET /receipts/{code}` returns the receipt to the customer who started the transfer, inside their tenant, and anyone else gets `404 receipt.not_found`, the same response as for a code that doesn't exist.

Before a transfer between currencies, `GET /fx/quotes?from=USD&to=BRL&amountMinor=10000` asks three simulated FX desks at the same time and returns the best rate, the converted amount in minor units and how each desk responded. Each desk has its own deadline, so the quote takes about as long as the slowest desk that responds, and a desk that hangs or fails is listed as `timed_out` or `failed` without holding up the rest. The deadline bounds the wait itself, so even a desk that ignores cancellation can't stretch the quote past it. The rate comes as `rateMicros`, an integer scaled by 1,000,000, so no amount ever goes through a floating-point number.

@example transfers startTransfer

@operations

## Events

The saga history lists each step with its outcome. When the credit fails, the saga adds the compensation, a refund to the source account, so the source statement shows both the transfer and the refund.

## Errors and troubleshooting

A business rejection from Accounts (422 or 404) becomes a failed step and starts the compensation, while an infrastructure error (5xx) is retried. So is any response that doesn't say for sure what happened: a timeout after the request went out, a 1xx or 3xx, or 409 `idempotency.in_progress` because Accounts is still running a write under the same key. The saga can't know yet whether the money moved, so it retries with the same reference and parks in `NeedsAttention` once the attempts run out, instead of compensating. Before any saga exists, the start reads the source account, so an unknown source returns 404 `account.not_found` and an Accounts outage returns 503 `accounts.unavailable` with `Retry-After`, set to the wait Accounts asked for when it gave one, between 1 and 30 seconds. The codes `transfer.invalid`, `transfer.forbidden`, `transfer.not_found` and `receipt.not_found` come from the Transfers API itself. An FX quote returns 400 `fx.invalid_pair` or `fx.invalid_amount` for bad input, and 503 `fx.no_quote` with `Retry-After` when no desk responds in time.

A cap on transfers in flight protects the runner. Above 5,000 overall or 2,000 per tenant (the defaults), a new transfer gets 503 `service_saturated` with `Retry-After`, although a key that was already accepted never gets that 503. With the waiting room on, as in Compose, that 503 is titled `transfer_queued` instead and carries a signed `queueToken` and your position: poll `GET /transfers/waiting-room` with the `Queue-Token` header and, once released, send the same request with the same `Idempotency-Key` and that header. A forged or borrowed token gets 403 `queue_token_invalid`, and an expired one gets 410 `queue_token_expired`. The line can live in one process or in Redis, and in Redis every replica shares it, so you can poll and submit through any replica with the same token. If Redis can't be reached, that poll returns 503 `service_saturated` with `Retry-After`, and a new transfer falls back to the plain cap. Starting a transfer also draws from the tenant's write quota, and once the quota is spent the API returns 429 `tenant_quota_exceeded` and no saga is created.

A parked transfer doesn't wait in silence. Within seconds it becomes an attention item with the step, the reason, the amount at risk in minor units, an owner and a deadline, 4 hours when money is at risk and 24 hours otherwise. Operators and admins of the same tenant read the queue at `GET /ops/transfers/attention`, take an item with `assign` and release the transfer with `POST /ops/transfers/{id}/resume` or `POST /ops/transfers/{id}/compensate`. All three need an `Idempotency-Key`, the two releases also need a reason and return 202, and every request lands in the audit trail at `GET /ops/transfers/{id}/actions`. Repeating a key returns the first answer with `Idempotency-Replayed: true`, so a late retry of an old assignment never takes the item back from its current owner. A resume repeats the stuck step with the same reference, so a credit that had already landed is not applied again, and the step's real outcome decides whether the transfer completes or compensates. That's why a step whose outcome is unknown can only be resumed: compensating it would either keep a debit that landed or refund a credit that did, so it returns 409 `saga.outcome_unknown`. Compensate is for a refund that ran out of retries, and it carries on from there. A transfer that isn't parked returns 409 `saga.not_parked`, a compensation once the credit is done returns 409 `saga.past_pivot`, and the same key on a different request returns 422 `idempotency.key_reuse`. The item closes on its own when the transfer finishes.

`GET /ops/transfers/in-transit` adds up the debits that have neither a credit nor a refund, per currency and by age bucket, counting each age from when the transfer started. Two alerts stay on while there's a problem: one while any saga is parked, and one once the oldest of those transfers passes 5 minutes. These endpoints are for staff only, and the agent tools send GET requests only, so an agent can't release a transfer.

## Scope and limits

The saga executor was measured once, on one machine, and the notes on that run make clear it is not a capacity claim. For comparison, Checkout uses choreography rather than this runner. The FX desks are simulations with a fixed rate table, not a market feed, and no transfer uses the quote yet. The attention queue has no screen in the console yet, and its two alerts were tested with promtool on synthetic series, not watched firing in a running Prometheus.
