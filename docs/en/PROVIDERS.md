# External providers: KYC, Open Banking and payments

Portuguese original: [../PROVEDORES.md](../PROVEDORES.md)

> **In plain words**
>
> - A real fintech depends on outside companies: one to verify who a customer is (KYC, "know your customer"), one to read bank accounts (Open Banking), one to take card payments.
> - This lab talks to each of them through a small interface (a "port"). There is always a fake provider that runs in every test, and an adapter for the real sandbox, and the same contract tests run against both.
> - The sandboxes were never actually run (no keys), so the real adapters are unproven. This is stated clearly below.
> - The last section covers the simulated bank used for payouts: a fake bank that fails in the ways real ones do, to prove our side copes.

Three ports in `Lab.Providers`, each with a fake provider that always runs, an adapter for the real sandbox, and a contract suite that applies to both.

| Port | Fake (always runs) | Real adapter | Sandbox |
|---|---|---|---|
| `IVerificationProvider` (KYC and KYB) | `FakeVerificationProvider` | none | does not exist: there is no account with an identity provider |
| `IAccountAggregator` (Open Banking) | `FakeAggregator`, in Plaid's shape | `PlaidAggregator` | optional, `PLAID_CLIENT_ID` and `PLAID_SECRET` |
| `IPaymentProcessor` (cards) | `FakePaymentProcessor`, in Stripe's shape | `StripePaymentProcessor` | optional, `STRIPE_TEST_SECRET_KEY` (only `sk_test_`) |

## Onboarding as a state machine

`Onboarding` is a pure record. The rules the provider does not decide live here:

```
Draft ──submit──> UnderReview ──approved──> Approved ──activate──> Active
                      │  ▲
              needs_info  └─ info provided
                      ▼
                  NeedsInfo        UnderReview ──rejected──> Rejected (final)
```

- **Nothing opens an account before approval.** `Activate` only passes from `Approved`.
- **Rejection is final.** An approval that arrives later is recorded as ignored and reopens nothing.
- **A late event does not move the state back.** A `NeedsInfo` that arrives after `Approved` is kept in the history and does not change the state.
- **The same event applied twice changes nothing**, by event id.
- **A company requires at least one ultimate beneficial owner** (KYB).
- **Signed webhook**, with the same scheme as the bank (`t=...,v1=...`, HMAC-SHA256 over `{t}.{body}`, 5 minutes of tolerance, several `v1` during rotation). The signature is checked before the body is read.

The fake provider decides by the end of the document number: `000` rejects, `111` asks for proof of address, `222` stays pending until someone decides, `333` asks for the beneficial owners (company only), anything else approves.

## How it is proven

1. **Contract per port**, written once. Aggregation: 5 checks (link token, single-use public token, accounts in minor units with currency, cursor sync without repeating a transaction, invalid token refused). Payment: 5 checks (a charge echoes the order, the same reference returns the same payment, a declined card becomes a failure with a code, the same reference with a different amount is refused, an idempotent refund limited to the amount paid). They run on the fake always and on the sandbox when there is a key.
2. **Adapters against responses in the documented shape.** Stripe: reference as `Idempotency-Key`, declined card (402) becomes a failed payment, reused key (400 `idempotency_error`) becomes a refusal, 5xx and a dropped network become "unavailable". Plaid: inverted sign (Plaid reports outflow as positive), decimal values converted to minor units, retry on `PRODUCT_NOT_READY`.
3. **Payment webhooks**: valid signature, altered body, wrong secret, missing header, old timestamp, secret rotation, unhandled event type and malformed body with a valid signature.
4. **Mutation**: I deliberately broke the final-state rule, the fake's idempotency, Plaid's sign and the signature check. Each one made a test fail.
5. **Architecture**: `Lab.Providers` does not know the broker, the database, a service or a web framework.

```bash
dotnet test tests/Unit/Lab.Providers.Tests                       # 43 pass, 10 skipped (sandbox)
PLAID_CLIENT_ID=... PLAID_SECRET=... dotnet test tests/Unit/Lab.Providers.Tests
STRIPE_TEST_SECRET_KEY=sk_test_... dotnet test tests/Unit/Lab.Providers.Tests
```

## What is not proven

- **The sandboxes never ran.** The 10 sandbox tests are skipped for lack of a key. The Plaid and Stripe adapters were written from the public documentation and checked only against responses in the documented shape. If the provider changed the format or one of my assumptions is wrong, it will only show up on the first run with a key.
- **No real KYC provider.** The verification contract exists only for the fake. Persona, Onfido and similar have their own formats and timelines.
- **No API and no screen.** The state machine and the ports are libraries. There is no onboarding endpoint, no KYC review screen and no persistence. The state lives in the memory of the tests.
- **Plaid Link in the browser.** The real login flow into the customer's bank (Plaid Link) is done in the front end and was not built. The sandbox works around it by creating the public token directly.
- **3-D Secure and customer actions.** `RequiresAction` exists in the type, but no test exercises it.
- **Plaid webhook** (transaction updates) was not implemented, only the cursor sync.
- **Disputes, payouts and reconciliation with Stripe.**

## The simulated bank

Portuguese original: [../BANCO-SIMULADO.md](../BANCO-SIMULADO.md) (Phase 15)

A real bank is not available to this lab, so money leaves through a **fake bank** that behaves the way a real provider behaves on bad days: it goes down, it is slow, it answers twice, it notifies out of order. The goal is not to imitate a bank. It is to prove that our side copes.

### The port

`IBankingProvider` (in `Lab.Banking`) has two operations: create a transfer and look it up by **reference**, which is ours and serves as the idempotency key at the provider. Creating twice with the same reference returns the same transfer. The core does not know any provider type, so replacing the fake bank with a real one means writing an adapter.

Two errors separate what matters: `BankRejectedException` (the bank refused for good, trying again does not help) and `BankUnavailableException` (5xx, timeout or dropped connection; the request may even have been processed).

### The payout

State machine in the Ledger: `Requested → Submitted → Settled | Failed`.

1. Requesting **holds the money immediately** (`wallet → hold`) and only then talks to the bank.
2. If the bank is down, the payout stays `Requested` with the money held. `POST /payouts/{id}/advance` tries again, and the bank does not create a second transfer because the reference is the same.
3. The bank notifies by webhook. `Settled` moves the money to the bank's account (`hold → clearing`). `Failed` returns it to the customer (`hold → wallet`).
4. A webhook that arrives before we record the submission, or twice, or out of order, is applied without a duplicate effect. A report that **contradicts** the final state (settled and then failed) is refused, moves no money and is left for reconciliation to decide.
5. An amount or currency different from what we sent is refused (`payout.amount_mismatch`).

### Signed webhook

Header `Bank-Signature: t=<unix>,v1=<hmac>`, where the HMAC-SHA256 covers `{t}.{body}`. The time is part of the signature, so a captured webhook cannot be replayed after 5 minutes. During secret rotation the header accepts several `v1` and the Ledger reads `Bank:WebhookSecret` and `Bank:WebhookSecretPrevious`. With no secret configured the route answers 503: closed, never open. The endpoint is anonymous on purpose, because the signature is the credential.

The response to the provider decides whether it resends: transient (concurrency) is 503 and it tries again; an unknown or contradictory event is 200 with `applied: false`, so it stops, and is left for reconciliation.

### Retry and circuit breaker

`Lab.Resilience`: retry with exponential backoff and jitter (the delay and the randomness are injected, so the test does not wait), and a breaker that opens after N consecutive failures, refuses immediately, and lets one probe through at a time after the pause time. The retry sits outside and the breaker inside: every attempt counts, and an open breaker ends the attempts immediately.

### The fake bank's chaos

Configurable at `POST /_chaos`, with a fixed seed to repeat a failure: `FailBeforeRate` (503 without doing anything), `TimeoutAfterRate` (does the work and answers 504, the worst case), `RejectRate` (the transfer ends as a failure), `DuplicateWebhookRate`, `ReorderRate`, `WebhookFailRate` and `SettleDelayMs`. Webhook delivery is at least once: what fails stays in the queue for the next round.

A destination that starts with `closed` is refused for good (422), which is how a definitive refusal is tested.

### What is proven

- **Chaos on (4 seeds), 30 payouts each:** with failure before, timeout after, rejection, duplicate webhook, out of order and failing delivery, all reach an outcome, the bank has exactly one transfer per payout, each settled payout matches a settled bank transfer, each customer's balance ends at 900 or 1,000, nothing stays held and the ledger balance closes at zero.
- **Mutation test:** with the fake bank deliberately made non-idempotent, these checks fail (5 of 5). I put the code back afterwards.
- **Timeout after the work:** the bank created the transfer, the Ledger did not find out, the new attempt does not create another.
- **Breaker end to end:** with the bank down, after 3 failures the Ledger stops calling (3 calls, out of 6 payouts) and the money stays held; when the bank comes back, the 6 settle.
- **Webhook:** missing, wrong, old or altered-body signature gives 401; no secret gives 503; an unknown payout event is acknowledged and ignored; a body that is not an event gives 400.
- In a container: a payout through the Ledger went through the fake bank and the signed webhook came back and settled it. All 49 API operations go through the typed client.

### What is not proven

- **No real bank.** The settlement times, the cut-off windows, the reconciliation file formats and the rate limits are invented.
- **In-memory idempotency:** the Ledger's idempotency key disappears if it restarts. The entry reference and the aggregate state hold the money anyway, but `Idempotency-Replayed` does not.
- **Stuck payout:** there is no sweeper. A payout that stayed `Requested` waits for an `advance` (from the customer or staff) or for the Phase 16 reconciliation (see [OPERACOES](../OPERACOES.md), Portuguese), which already shows what the bank settled and the ledger does not know.
- **No metrics or alert** for the open breaker or for refused webhooks.
- **One bank per tenant does not exist yet:** the Ledger talks to a single configured provider.
