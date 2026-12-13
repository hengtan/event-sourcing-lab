# External providers: KYC, Open Banking and payments

Portuguese original: [../PROVEDORES.md](../PROVEDORES.md)

> **In plain words**
>
> - A real fintech depends on outside companies: one to verify who a customer is (KYC, "know your customer"), one to read bank accounts (Open Banking), one to take card payments.
> - This lab talks to each of them through a small interface (a "port"). Every port has a fake provider that runs in every test and an adapter for the real sandbox, and the same contract tests run against both.
> - The sandboxes were never actually run (no keys), so the real adapters are unproven, and the page says so plainly below.
> - The last section covers the simulated bank used for payouts, a fake bank that fails the way real ones do so you can see our side cope.

This page shows how the lab talks to the providers a fintech depends on, and which parts of that are backed by tests. Each provider sits behind a port in `Lab.Providers`. Every port has a fake that always runs, an adapter for the real sandbox, and one contract suite that covers both, so swapping the fake for the real thing doesn't touch the rest of the code.

| Port | Fake (always runs) | Real adapter | Sandbox |
|---|---|---|---|
| `IVerificationProvider` (KYC and KYB) | `FakeVerificationProvider` | none | does not exist: there is no account with an identity provider |
| `IAccountAggregator` (Open Banking) | `FakeAggregator`, in Plaid's shape | `PlaidAggregator` | optional, `PLAID_CLIENT_ID` and `PLAID_SECRET` |
| `IPaymentProcessor` (cards) | `FakePaymentProcessor`, in Stripe's shape | `StripePaymentProcessor` | optional, `STRIPE_TEST_SECRET_KEY` (only `sk_test_`) |

## Onboarding as a state machine

`Onboarding` is a pure record, and it owns the rules the provider doesn't decide:

```
Draft ──submit──> UnderReview ──approved──> Approved ──activate──> Active
                      │  ▲
              needs_info  └─ info provided
                      ▼
                  NeedsInfo        UnderReview ──rejected──> Rejected (final)
```

- No account opens before approval, because `Activate` only leaves `Approved`.
- Rejection is final. An approval that shows up later is recorded as ignored and reopens nothing.
- A late event never moves the state back. If a `NeedsInfo` arrives after `Approved`, it goes into the history and the state stays put.
- Applying the same event twice changes nothing, since events are deduplicated by id.
- A company needs at least one ultimate beneficial owner (KYB).
- The webhook is signed with the same scheme as the bank (`t=...,v1=...`, HMAC-SHA256 over `{t}.{body}`, 5 minutes of tolerance, several `v1` values during rotation), and the signature is checked before the body is read.

The fake provider decides based on how the document number ends: `000` rejects, `111` asks for proof of address, `222` stays pending until someone decides, `333` asks for the beneficial owners (companies only), and anything else approves.

## How it is proven

1. Each port has one contract, written once. Aggregation has 5 checks: link token, single-use public token, accounts in minor units with a currency, cursor sync that never repeats a transaction, and an invalid token refused. Payments also has 5: a charge echoes the order, the same reference returns the same payment, a declined card becomes a failure with a code, the same reference with a different amount is refused, and a refund is idempotent and capped at the amount paid. Both suites always run against the fake, and against the sandbox when a key is present.
2. The adapters are tested against responses in the documented shape. For Stripe, the reference goes out as `Idempotency-Key`, a declined card (402) becomes a failed payment, a reused key (400 `idempotency_error`) becomes a refusal, and a 5xx or a dropped network becomes "unavailable". For Plaid, the sign is flipped (Plaid reports outflow as positive), decimal values are converted to minor units, and `PRODUCT_NOT_READY` triggers a retry.
3. Payment webhook tests cover a valid signature, an altered body, a wrong secret, a missing header, an old timestamp, secret rotation, an unhandled event type, and a malformed body with a valid signature.
4. For mutation testing, I deliberately broke the final-state rule, the fake's idempotency, Plaid's sign and the signature check, and each break made a test fail.
5. On architecture, `Lab.Providers` knows nothing about the broker, the database, any service or any web framework.

```bash
dotnet test tests/Unit/Lab.Providers.Tests                       # 43 pass, 10 skipped (sandbox)
PLAID_CLIENT_ID=... PLAID_SECRET=... dotnet test tests/Unit/Lab.Providers.Tests
STRIPE_TEST_SECRET_KEY=sk_test_... dotnet test tests/Unit/Lab.Providers.Tests
```

## Bank per tenant

Money leaves through the `IBankingProvider` port (in `Lab.Banking`), and each tenant can talk to a different partner bank: tenant `uk` to one bank, tenant `us` to another, each with its own protocol. The Ledger asks `IBankingProviderRegistry` which bank the tenant uses and from then on only talks to the port, which is why the domain (`Lab.Ledger.Domain`) didn't have to change.

### Three ways to configure, and nothing in between

| Configuration | Behavior |
|---|---|
| Nothing under `Bank` | No bank. The payout is accepted, the money stays held and waits for a bank (as before) |
| Only `Bank:BaseUrl` | One bank for every tenant, chosen on purpose (as before) |
| `Bank:Providers:{name}` and `Bank:Tenants:{tenant}={name}` | One bank per tenant. A tenant without a route has no bank |

```
Bank__Providers__bank-a__Adapter=transfers-v1
Bank__Providers__bank-a__BaseUrl=https://bank-a.example
Bank__Providers__bank-a__ApiKey=...
Bank__Providers__bank-a__WebhookSecret=...
Bank__Providers__bank-a__TimeoutSeconds=10
Bank__Providers__bank-a__RetryAttempts=4
Bank__Providers__bank-a__RetryBaseMs=200
Bank__Providers__bank-a__BreakAfter=5
Bank__Providers__bank-a__BreakSeconds=30
Bank__Providers__bank-a__MaxConcurrency=64
Bank__Providers__bank-b__Adapter=payments-v2
Bank__Providers__bank-b__BaseUrl=https://bank-b.example
Bank__Tenants__uk=bank-a
Bank__Tenants__us=bank-b
```

- Every provider gets its own HTTP client, timeout, retry, circuit breaker and bulkhead. The breaker is named `bank:{name}`, and the bulkhead caps how many calls to that provider can be in flight (`MaxConcurrency`); once it's full, it refuses right away instead of queueing. Because the bulkhead wraps the adapter from the outside, that refusal never reaches the breaker.
- It fails closed. A tenant without a route gets `422 payout.bank_not_configured` before any money is held, and nothing is sent to any bank. If an existing payout loses its route, it gets the same error on `advance` and the money stays held, while reconciliation for that tenant answers `422 bank.not_configured`. There's no default route, so a tenant never ends up on another tenant's bank.
- A configuration error stops startup. A route to a provider that doesn't exist, an unknown adapter, a `BaseUrl` that isn't http or https, an empty `ApiKey`, a number that isn't a positive whole number, a tenant missing from the tenant catalog, or `Bank:BaseUrl` mixed with `Bank:Providers` all keep the Ledger from starting, and the message names the bad key.
- Each provider has its own webhook. A bank posts to `POST /webhooks/bank/{name}`, signed with that provider's secret, and the event only applies to a payout whose tenant is routed to that provider. Otherwise the answer is 200 with `applied: false` and `payout.wrong_bank`, and no money moves. The event's idempotency key includes the provider name, so two banks that happen to use the same event id don't collide. The old `POST /webhooks/bank` route stays for single-bank mode.

### Two adapters

| Adapter | Protocol |
|---|---|
| `transfers-v1` (`HttpBankingProvider`) | `POST /transfers`, `X-Api-Key`, status `pending`, `settled`, `failed`, error `{ "code": "bank.x" }` |
| `payments-v2` (`PaymentsV2BankingProvider`) | `POST /v2/payments`, `Authorization: Bearer`, amount as `{ "minor", "currency" }`, states `accepted`, `booked`, `rejected`, error `{ "error": { "reason": "x" } }` |

FakeBank speaks both protocols on top of the same engine, with the same programmable faults. Both adapters share `BankHttp`, which turns a dropped connection, a timeout, a 5xx, a 408, a 429 or an open breaker into `BankUnavailableException`.

### How to add a new bank

1. Write the adapter: a class in `src/Services/Ledger/Lab.Ledger.Infrastructure` that implements `IBankingProvider` and translates the bank's protocol. It creates a transfer with our reference as the idempotency key, looks transfers up by reference (an unknown one returns `null`), and reads the statement in minor units. A final refusal becomes `BankRejectedException` with a `bank.*` code, and anything that may have been processed becomes `BankUnavailableException`. Use `BankHttp.GuardAsync` and `BankHttp.SendAsync` so you inherit retry, the breaker and error classification.
2. Name the adapter with an `Adapter` constant on the class, then add that name to `BankConfiguration.Adapters` and to the `switch` in `BankProviderRuntime.Create`. If the bank doesn't authenticate with `X-Api-Key`, set up the client in `AddRoutedBanks`.
3. Configure a `Bank:Providers:{name}` block with `Adapter`, `BaseUrl`, `ApiKey`, `WebhookSecret` and the policies, plus a `Bank:Tenants:{tenant}={name}` entry for every tenant that moves to that bank. The tenant has to exist in the tenant catalog.
4. Add the tenant and the provider to the contract, in the `TenantBankLab.Settings` configuration in `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs`. The `BankingContractTests` suite runs the port's 7 promises against every configured tenant, through the same registration the Ledger uses.
5. Point the webhook. If the bank signs the way FakeBank does, pointing it at `/webhooks/bank/{name}` is enough; if its webhook uses a different format, you'll need a webhook translator too (see what is not proven).

The domain, commands, handlers, saga, ledger and HTTP contracts stay exactly as they are.

### How it is proven

```bash
dotnet test tests/Unit/Lab.Ledger.Tests --filter BankRoutingTests                         # 23 pass
dotnet test tests/Integration/Lab.Ledger.IntegrationTests --filter "TenantBankTests|BankingContractTests"   # 21 pass
```

- Resolution (unit): the map sends each tenant to its provider regardless of case, and a tenant with no route, or an empty or blank one, throws `BankNotConfiguredException`. The 10 wrong configurations under test stop startup and name the key, each provider reads its own timeout, retry, breaker and bulkhead, and two tenants resolve to two instances with separate breakers and bulkheads.
- Isolation (unit): with bank A answering 503, A's breaker opens after 2 calls while B's stays closed and keeps answering. With A hanging, A's bulkhead fills up (2 of 2) and the third call is refused right away; B still answers and A's breaker doesn't open.
- Two real hosts over HTTP (integration): two FakeBanks and one Ledger. The `uk` payout reaches only bank A, in GBP, the `us` payout reaches only bank B, in USD, and each settles through its own webhook. With bank A stuck on 503, `uk` makes 3 calls and stops (breaker open, money held) while 4 `us` payouts settle at bank B. Tenant `br`, which has no bank, gets a 422 with its balance intact, nothing held and zero calls to either bank. A webhook signed by bank A for a `us` payout settles nothing, and A's secret used on B's route gets a 401. Each tenant's reconciliation reads its own bank's statement, and a route to a provider that doesn't exist keeps the Ledger from starting.
- Contract (integration): the same 7 checks run on `transfers-v1` and `payments-v2`. The transfer echoes the request in minor units, the same reference returns the same transfer, the same reference with another amount is refused, a closed destination is a final refusal, lookup by reference works and an unknown reference comes back as `null`, a statement line carries amount and currency, and a 5xx counts as unavailable. One extra check makes sure both adapters are covered.
- Mutation: making a tenant without a route fall back to the first provider broke 4 unit tests and 1 integration test, and sharing one breaker across providers broke 3 unit tests and 1 integration test. I put the code back afterwards.

## What is not proven

- Bank per tenant has never run against a real bank. Both protocols belong to FakeBank, and `payments-v2` was designed to differ from `transfers-v1`, not copied from an existing bank.
- Webhooks in other formats aren't supported yet. Both providers send the webhook in the same format with the same signature scheme, so a bank with a different format needs a translator that doesn't exist yet.
- Moving a tenant to another bank with payouts in flight isn't handled. If `Bank:Tenants:uk` changes provider, the old bank's webhook for a payout already sent there is refused as `payout.wrong_bank`, and reconciliation reads the new bank's statement. There's no migration and no test for it.
- Configuration can't change at run time. Routes and providers are read at startup, so any change means restarting the Ledger.
- There are no per-provider metrics or alerts for an open breaker or a full bulkhead.
- The demo and containers still run in single-bank mode (`docker-compose` and k8s), which means per-tenant mode only runs in the tests.
- The sandboxes never ran. The 10 sandbox tests are skipped for lack of a key, and the Plaid and Stripe adapters were written from the public documentation and checked only against responses in the documented shape. If a provider changed its format, or one of my assumptions is wrong, you'll only find out on the first run with a key.
- There's no real KYC provider. The verification contract exists only for the fake, and Persona, Onfido and similar services have their own formats and timelines.
- There's no API and no screen. The state machine and the ports are libraries: no onboarding endpoint, no KYC review screen and no persistence, and the state lives in the tests' memory.
- Plaid Link in the browser wasn't built. That's the real flow where the customer signs in to their own bank from the front end; the sandbox works around it by creating the public token directly.
- 3-D Secure and customer actions are out: `RequiresAction` exists in the type, but no test exercises it.
- The Plaid webhook (transaction updates) wasn't implemented, only the cursor sync.
- Disputes, payouts and reconciliation with Stripe don't exist either.

## The simulated bank

Portuguese original: [../BANCO-SIMULADO.md](../BANCO-SIMULADO.md) (Phase 15)

The lab has no real bank, so money leaves through a fake bank that behaves the way a real provider does on a bad day: it goes down, it's slow, it answers twice, and it notifies out of order. The point isn't to imitate a bank, it's to prove our side copes.

### The port

`IBankingProvider` (in `Lab.Banking`) has two operations: create a transfer, and look it up by reference. The reference is ours, and the provider uses it as the idempotency key, so creating twice with the same reference returns the same transfer. The core knows no provider type, which means replacing the fake bank with a real one is a matter of writing an adapter.

Two errors separate the cases that matter. `BankRejectedException` means the bank refused for good and trying again won't help, while `BankUnavailableException` covers a 5xx, a timeout or a dropped connection, where the request may even have gone through.

### The payout

The Ledger runs it as a state machine: `Requested → Submitted → Settled | Failed`.

1. A request holds the money immediately (`wallet → hold`) and only then talks to the bank.
2. If the bank is down, the payout stays `Requested` with the money held. `POST /payouts/{id}/advance` tries again, and the bank doesn't create a second transfer because the reference is the same.
3. The bank reports back by webhook. `Settled` moves the money to the bank's account (`hold → clearing`), and `Failed` returns it to the customer (`hold → wallet`).
4. A webhook that arrives before we record the submission, twice, or out of order is applied without a duplicate effect. A report that contradicts the final state (settled, then failed) is refused, moves no money, and is left for reconciliation to decide.
5. An amount or currency different from what we sent is refused (`payout.amount_mismatch`).

### Signed webhook

The header is `Bank-Signature: t=<unix>,v1=<hmac>`, where the HMAC-SHA256 covers `{t}.{body}`. Because the timestamp is part of the signature, a captured webhook can't be replayed after 5 minutes. During secret rotation the header accepts several `v1` values, and the Ledger reads both `Bank:WebhookSecret` and `Bank:WebhookSecretPrevious`. With no secret configured the route answers 503, so it stays closed rather than open. The endpoint is anonymous on purpose, because the signature is the credential.

The response tells the provider whether to resend. A transient problem (concurrency) gets a 503, so it tries again; an unknown or contradictory event gets a 200 with `applied: false`, so it stops, and the event is left for reconciliation.

### Retry and circuit breaker

`Lab.Resilience` provides retry with exponential backoff and jitter, with the delay and the randomness injected so tests don't actually wait. It also provides a breaker that opens after N consecutive failures, refuses immediately while open, and lets one probe through at a time once the pause is over. The retry sits outside and the breaker inside, so every attempt counts and an open breaker ends the attempts right away.

### The fake bank's chaos

You configure it at `POST /_chaos`, with a fixed seed so a failure can be repeated: `FailBeforeRate` (503 without doing anything), `TimeoutAfterRate` (does the work and answers 504, the worst case), `RejectRate` (the transfer ends as a failure), `DuplicateWebhookRate`, `ReorderRate`, `WebhookFailRate` and `SettleDelayMs`. Webhook delivery is at least once, so anything that fails stays in the queue for the next round.

A destination that starts with `closed` is refused for good (422), which is how the tests exercise a definitive refusal.

### What is proven

- Chaos on (4 seeds), 30 payouts each: with failure before, timeout after, rejection, duplicate webhook, out-of-order delivery and failing delivery all enabled, every payout reaches an outcome. The bank holds exactly one transfer per payout, each settled payout matches a settled bank transfer, each customer's balance ends at 900 or 1,000, nothing stays held, and the ledger balance closes at zero.
- Mutation test: with the fake bank deliberately made non-idempotent, these checks fail (5 of 5). I put the code back afterwards.
- Timeout after the work: the bank created the transfer and the Ledger never heard back, yet the new attempt doesn't create another one.
- Breaker end to end: with the bank down, the Ledger stops calling after 3 failures (3 calls for 6 payouts) and the money stays held; when the bank comes back, all 6 settle.
- Webhook: a missing, wrong, old or altered-body signature gives 401, no secret gives 503, an event for an unknown payout is acknowledged and ignored, and a body that isn't an event gives 400.
- In a container, a payout through the Ledger went through the fake bank, and the signed webhook came back and settled it. All 49 API operations go through the typed client.

### What is not proven

- There's no real bank. Settlement times, cut-off windows, reconciliation file formats and rate limits are all invented.
- Idempotency is in memory, so the Ledger's idempotency key disappears on restart. The entry reference and the aggregate state still protect the money, but `Idempotency-Replayed` doesn't survive.
- A stuck payout has no sweeper. A payout left in `Requested` waits for an `advance` (from the customer or staff) or for the Phase 16 reconciliation (see [OPERACOES](../OPERACOES.md), Portuguese), which already shows what the bank settled and the ledger doesn't know about.
- There are no metrics or alerts for an open breaker or for refused webhooks.
- Bank per tenant exists, but only in the tests. The Ledger already picks the provider by tenant (`Bank:Providers` and `Bank:Tenants`, see "Bank per tenant" above), and FakeBank speaks a second protocol (`/v2/payments`), but `docker-compose` and k8s still run one bank.
