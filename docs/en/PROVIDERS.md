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

## Bank per tenant

Money leaves through the `IBankingProvider` port (in `Lab.Banking`). Each tenant can talk to a different partner bank: tenant `uk` to one bank, tenant `us` to another, each with its own protocol. The Ledger asks `IBankingProviderRegistry` which bank the tenant has and from then on only talks to the port. The domain (`Lab.Ledger.Domain`) did not change.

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

- **Each provider has its own HTTP client, timeout, retry, circuit breaker and bulkhead.** The breaker is named `bank:{name}` and the bulkhead caps how many calls to that provider are in flight (`MaxConcurrency`). When it is full it refuses at once instead of queueing. The bulkhead wraps the adapter from outside, so that refusal never reaches the breaker.
- **Fail closed.** A tenant without a route gets `422 payout.bank_not_configured` before any money is held, and nothing is sent to any bank. A payout that already existed and lost its route gets the same error on `advance` and the money stays held. Reconciliation for that tenant answers `422 bank.not_configured`. There is no default route: a tenant never uses another tenant's bank.
- **A configuration error stops startup.** A route to a provider that does not exist, an unknown adapter, a `BaseUrl` that is not http or https, an empty `ApiKey`, a number that is not a positive whole number, a tenant missing from the tenant catalog, or `Bank:BaseUrl` mixed with `Bank:Providers`: the Ledger does not start and the message names the wrong key.
- **Webhook per provider.** Each bank posts to `POST /webhooks/bank/{name}`, signed with that provider's secret. The event only applies to a payout whose tenant is routed to that provider; otherwise the answer is 200 with `applied: false` and `payout.wrong_bank`, and no money moves. The event's idempotency key carries the provider name, so two banks with the same event id are not confused. The old `POST /webhooks/bank` route stays for the single-bank mode.

### Two adapters

| Adapter | Protocol |
|---|---|
| `transfers-v1` (`HttpBankingProvider`) | `POST /transfers`, `X-Api-Key`, status `pending`, `settled`, `failed`, error `{ "code": "bank.x" }` |
| `payments-v2` (`PaymentsV2BankingProvider`) | `POST /v2/payments`, `Authorization: Bearer`, amount as `{ "minor", "currency" }`, states `accepted`, `booked`, `rejected`, error `{ "error": { "reason": "x" } }` |

FakeBank speaks both protocols over the same engine, with the same programmable faults. The two adapters share `BankHttp`: a dropped connection, a timeout, 5xx, 408 and 429 become `BankUnavailableException`; so does an open breaker.

### How to add a new bank

1. **Adapter.** A class in `src/Services/Ledger/Lab.Ledger.Infrastructure` that implements `IBankingProvider` and translates the bank's protocol: create a transfer with our reference as the idempotency key, look it up by reference (unknown returns `null`), and the statement in minor units. A final refusal becomes `BankRejectedException` with a `bank.*` code; anything that may have been processed becomes `BankUnavailableException`. Use `BankHttp.GuardAsync` and `BankHttp.SendAsync` to inherit retry, breaker and error classification.
2. **Adapter name.** An `Adapter` constant on the class, added to `BankConfiguration.Adapters` and to the `switch` in `BankProviderRuntime.Create`. If authentication is not `X-Api-Key`, set up the client in `AddRoutedBanks`.
3. **Configuration.** A `Bank:Providers:{name}` block with `Adapter`, `BaseUrl`, `ApiKey`, `WebhookSecret` and the policies, and `Bank:Tenants:{tenant}={name}` for every tenant that moves to that bank. The tenant must exist in the tenant catalog.
4. **Contract.** Add the tenant and the provider to the configuration in `TenantBankLab.Settings` in `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs`. The `BankingContractTests` suite runs the 7 promises of the port against every configured tenant, through the same registration the Ledger uses.
5. **Webhook.** If the bank signs like FakeBank, pointing it at `/webhooks/bank/{name}` is enough. If its webhook has another format, a webhook translator is needed too (see what is not proven).

What does not change: domain, commands, handlers, saga, ledger and HTTP contracts.

### How it is proven

```bash
dotnet test tests/Unit/Lab.Ledger.Tests --filter BankRoutingTests                         # 23 pass
dotnet test tests/Integration/Lab.Ledger.IntegrationTests --filter "TenantBankTests|BankingContractTests"   # 21 pass
```

- **Resolution (unit):** the map takes each tenant to its provider regardless of case; a tenant without a route, empty or blank, throws `BankNotConfiguredException`; 10 wrong configurations stop startup and name the key; each provider reads its own timeout, retry, breaker and bulkhead; two tenants resolve to two instances with distinct breakers and bulkheads.
- **Isolation (unit):** with bank A answering 503, A's breaker opens after 2 calls and B's stays closed and answering. With A hanging, A's bulkhead fills (2 of 2), the third call is refused at once, B answers, and A's breaker does not open.
- **Two real hosts over HTTP (integration):** two FakeBanks and one Ledger. The `uk` payout reaches only bank A in GBP, the `us` payout only bank B in USD, and each settles through its own webhook. With bank A always answering 503, `uk` makes 3 calls and stops (breaker open, money held) while 4 `us` payouts settle at bank B. Tenant `br`, with no bank, gets 422 with its balance intact, nothing held and zero calls to either bank. A webhook signed by bank A for a `us` payout settles nothing; signed with A's secret on B's route it gets 401. Reconciliation for each tenant reads its own bank's statement. A route to a provider that does not exist keeps the Ledger from starting.
- **Contract (integration):** the same 7 checks on `transfers-v1` and `payments-v2`: the transfer echoes the request in minor units, the same reference returns the same transfer, the same reference with another amount is refused, a closed destination is a final refusal, lookup by reference and an unknown reference as `null`, a statement line with amount and currency, and 5xx as unavailable. Plus one check that both adapters are covered.
- **Mutation:** making a tenant without a route fall back to the first provider broke 4 unit tests and 1 integration test. A breaker shared between providers broke 3 unit tests and 1 integration test. I put the code back afterwards.

## What is not proven

- **Bank per tenant with a real bank.** Both protocols are FakeBank's. `payments-v2` was designed to differ from `transfers-v1`, not copied from an existing bank.
- **Webhook in another format.** Both providers send the webhook in the same format and with the same signature scheme. A bank with another webhook format needs a translator that does not exist yet.
- **Moving a tenant to another bank with payouts in flight.** If `Bank:Tenants:uk` changes provider, the old bank's webhook for a payout already sent there is refused as `payout.wrong_bank`, and reconciliation reads the new bank's statement. There is no migration and no test of it.
- **Configuration at run time.** Routes and providers are read at startup. Changing them needs a Ledger restart.
- **Metrics per provider.** There is no metric or alert for an open breaker or a full bulkhead per provider.
- **Demo and containers.** `docker-compose` and k8s stay in single-bank mode. The per-tenant mode only runs in the tests.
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
- **Bank per tenant exists, but only in the tests:** the Ledger already chooses the provider by tenant (`Bank:Providers` and `Bank:Tenants`, see "Bank per tenant" above), and FakeBank speaks a second protocol (`/v2/payments`). `docker-compose` and k8s still run one bank.
