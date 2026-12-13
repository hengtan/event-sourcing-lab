---
title: FakeBank
lead: A simulated core bank that fails on purpose, so our side can be tested on its bad days.
sources:
  - docs/BANCO-SIMULADO.md
  - docs/en/PROVIDERS.md
  - src/Services/FakeBank
---
## Fundamentals

FakeBank sits behind the `IBankingProvider` port, which has two operations: create a transfer and look it up by our reference. Creating twice with the same reference returns the same transfer. The goal is not to imitate a bank. It is to prove that our side survives one. FakeBank speaks two wire protocols over the same engine and the same faults: `/transfers` with an `X-Api-Key`, and `/v2/payments` with a bearer key, money as an object and its own state names. Each is read by its own adapter, so the ledger can route each tenant to a different bank.

## Implementation guide

Failures are switched on with `POST /_chaos` and a fixed seed, so a failure can be repeated: `FailBeforeRate`, `TimeoutAfterRate`, `RejectRate`, `DuplicateWebhookRate`, `ReorderRate` and `WebhookFailRate`, plus a settlement delay. The worst case is the timeout after the work was done.

## Events

The bank reports by webhook. The header `Bank-Signature: t=<unix>,v1=<hmac>` carries an HMAC-SHA256 over the timestamp and the body, so a captured webhook cannot be replayed after 5 minutes. During secret rotation the header can carry several `v1` values. With a bank per tenant, each bank posts to `/webhooks/bank/{provider}` with its own secret, and an event only moves a payout of a tenant routed to that bank.

## Errors and troubleshooting

A missing, wrong, old or altered signature answers 401. No configured secret answers 503. A body that is not an event answers 400. An unknown event is acknowledged with `applied: false` so the bank stops retrying. A destination that starts with `closed` is refused for good with 422.

## Scope and limits

No real bank was involved. Settlement times, cut-off windows, reconciliation file formats and rate limits are invented. The bank per tenant runs in the tests, not on the demo, which keeps one provider. Both protocols are invented, and a bank whose webhook has another format would need a translator that does not exist. There are no metrics or alerts for an open breaker or a full bulkhead.
