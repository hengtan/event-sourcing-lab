---
title: FakeBank
lead: A simulated core bank that fails on purpose, so our side can be tested on its bad days.
sources:
  - docs/BANCO-SIMULADO.md
  - docs/en/PROVIDERS.md
  - src/Services/FakeBank
---
## Fundamentals

FakeBank sits behind the `IBankingProvider` port, which has two operations: create a transfer and look it up by our reference. Creating twice with the same reference returns the same transfer. The point is not to imitate a bank but to prove that our side survives one.

FakeBank speaks two wire protocols over the same engine and the same faults: `/transfers` with an `X-Api-Key`, and `/v2/payments` with a bearer key, money as an object and its own state names. Each protocol has its own adapter, which is what lets the ledger route each tenant to a different bank.

## Implementation guide

You switch failures on with `POST /_chaos` and a fixed seed, so any failure can be repeated exactly. The knobs are `FailBeforeRate`, `TimeoutAfterRate`, `RejectRate`, `DuplicateWebhookRate`, `ReorderRate` and `WebhookFailRate`, plus a settlement delay. The hardest case is the timeout that arrives after the work was already done.

## Events

The bank reports back by webhook. The header `Bank-Signature: t=<unix>,v1=<hmac>` carries an HMAC-SHA256 over the timestamp and the body, so a captured webhook cannot be replayed after 5 minutes, and during a secret rotation the header can carry several `v1` values. With a bank per tenant, each bank posts to `/webhooks/bank/{provider}` with its own secret, and an event can only move a payout of a tenant routed to that bank.

## Errors and troubleshooting

A missing, wrong, old or altered signature gets 401, and a missing secret on our side gets 503. A body that isn't an event gets 400, while an unknown event is acknowledged with `applied: false` so the bank stops retrying. A destination that starts with `closed` is rejected for good with 422.

## Scope and limits

No real bank was involved, so settlement times, cut-off windows, reconciliation file formats and rate limits are all invented. The bank per tenant runs in the tests but not on the demo, which keeps a single provider. Both protocols are invented too, and a bank whose webhook uses another format would need a translator that does not exist yet. There are no metrics or alerts for an open breaker or a full bulkhead.
