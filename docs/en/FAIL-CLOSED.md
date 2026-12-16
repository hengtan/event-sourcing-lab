# Fail closed: an uncertain answer is never a success

This page walks you through what the lab does when a bank, a provider or the network answers with something you can't read as a definite outcome, and how money sums in the ledger are protected against 64-bit overflow. There's one rule behind all of it: an uncertain answer leaves the money where it was, opens an item in the ops queue and bumps a metric. It never settles, never refunds and never disappears quietly.

Portuguese version: [../FALHA-FECHADA.md](../FALHA-FECHADA.md).

## The rule and why it exists

A timeout after the request went out, a body that isn't JSON and a status the code doesn't know all share one problem: the money may or may not have moved. Treat that as a success and you pay twice when the customer retries; treat it as a failure and you refund money that may already be gone. So the lab keeps three answers apart and never blends them:

- A definite refusal (a 4xx from the bank, a declined card): the payment fails and the money comes back.
- Unavailable (no connection, a timeout, a 5xx, 408 or 429): the request may have been processed, so it stays pending and can only be retried with the same reference.
- Unknown outcome (the provider answered, but not with anything you can trust): the money stays held and a person decides.

Visibility reuses what was already there. In the ledger the item goes into the same ops queue that reconciliation uses (`OpsService.DetectAsync`, with an owner, a deadline and a history), and it closes itself once the definite outcome arrives. In transfers between accounts the uncertainty becomes an exception, so the saga retries with the same reference and, once its attempts run out, parks in `NeedsAttention`. The new metric is `lab.external.outcome_unknown`, tagged with `source` (bank, bank_webhook, bank_statement, card_network, stripe, stripe_webhook, plaid, verification_webhook, accounts) and `reason` (unavailable, unreadable_body, unknown_status, mismatched_body, unexpected_http, unknown_event, unapplied).

## The audited sites

| Site | File | Before | Now | Test |
|---|---|---|---|---|
| Payout submit that times out after sending | `Lab.Ledger.Application/PayoutHandlers.cs` | The payout stayed requested and the money held, but nothing showed up for operations | Still requested and held, plus a `bank.outcome_unknown` item and a metric; the item closes itself when the bank answers | `FailClosedPayoutTests` |
| A bank 2xx with an unreadable or empty body | `Lab.Ledger.Infrastructure/BankHttp.cs`, `HttpBankingProvider.cs`, `PaymentsV2BankingProvider.cs` | A `JsonException` or `NullReferenceException` escaped as a 500 | `BankOutcomeUnknownException`; the payout answers `payout.bank_outcome_unknown` and opens an item | `FailClosedBankAdapterTests`, `FailClosedPayoutTests` |
| An unknown transfer status | `PayoutHandlers.cs`, `PaymentsV2BankingProvider.cs` | On the v1 protocol a number outside the enum got through and the payout sat as submitted with nobody told; on v2 it became unavailable | Unknown outcome, the payout stays requested, an item opens | `FailClosedPayoutTests`, `FailClosedBankAdapterTests` |
| A 2xx about another reference, amount or currency | `PayoutHandlers.cs` | The payout was marked submitted, or settled, on whatever the bank said | Unknown outcome, nothing settles, an item opens | `FailClosedPayoutTests` |
| A 1xx or 3xx from the bank | `BankHttp.cs` | Read as a refusal, which refunded the money | Unknown outcome | `FailClosedBankAdapterTests` |
| A 4xx with an unreadable body | `HttpBankingProvider.cs` | A `JsonException` instead of the refusal | Still a refusal, coded `bank.http_4xx` | `FailClosedBankAdapterTests` |
| A bank statement with no body | `HttpBankingProvider.cs`, `PaymentsV2BankingProvider.cs`, `ReconciliationService.cs` | Became an empty statement, and reconciliation closed real divergences as healed | Unknown outcome, nothing is compared or closed, a `statement:{currency}` item opens and the endpoint answers 502 | `FailClosedReconciliationTests`, `FailClosedBankAdapterTests` |
| A signed webhook of an unknown type | `PayoutHandlers.cs` | Answered success and the event was gone | Nothing moves, a `bank.event_unapplied` item opens | `FailClosedPayoutTests` |
| A webhook with another amount, one that contradicts the book, or from the wrong bank | `PayoutHandlers.cs` | Answered 200 with `applied=false`, and only the settled-payout reconciliation could catch it | Same answer to the bank, plus a `bank.event_unapplied` item | `FailClosedPayoutTests` |
| A card reversal that arrives before its authorization | `CardNetworkProcessor.cs` | Ignored, so when the authorization showed up the money stayed held for good | Parked with a `card.orphan_reversal` item and applied when the authorization arrives | `FailClosedCardNetworkTests` |
| A card capture, settlement or reversal the ledger refuses | `CardNetworkProcessor.cs` | Returned `Flagged` or `Ignored` with no item | Opens `card.unapplied` | `A_network_capture_refused_by_the_book_after_passing_every_check_opens_card_unapplied` in `LedgerFaultPointTests` |
| Stripe: an unknown intent status | `Lab.Providers/Payments/StripePaymentProcessor.cs` | Any unknown status became `Failed`, `processing` included | `processing` becomes `Processing`; any other unknown status is `ProviderOutcomeUnknownException` | `StripeFailClosedTests` |
| Stripe: an unreadable body, no id, no amount or another amount | `StripePaymentProcessor.cs` | A missing amount assumed the requested one; a missing id crashed | Unknown outcome | `StripeFailClosedTests` |
| Stripe and Plaid: a timeout after sending | `StripePaymentProcessor.cs`, `PlaidAggregator.cs` | A raw `TaskCanceledException` | `ProviderUnavailableException`, to retry with the same reference | `StripeFailClosedTests`, `PlaidFailClosedTests` |
| Plaid: a missing current balance or an unreadable field | `Lab.Providers/Aggregation/PlaidAggregator.cs` | A missing balance became zero; a missing field crashed | Unknown outcome | `PlaidFailClosedTests` |
| A payment webhook with an unreadable field or an unknown type | `Lab.Providers/Payments/PaymentPort.cs` | An amount that wasn't a number crashed; an unknown type wasn't counted anywhere | `webhook.malformed`; an unknown type is still `webhook.unsupported_type` and now shows up in the metric | `WebhookFailClosedTests` |
| A verification webhook with a numeric or unknown status | `Lab.Providers/Verification/VerificationPort.cs` | A number outside the enum got through and the state machine ignored it | `webhook.malformed` | `WebhookFailClosedTests` |
| Transfers: Accounts still running a write under the same key | `Lab.Transfers.Host/HttpAccountsGateway.cs` | `idempotency.in_progress` read as a refusal, and the saga refunded a credit that could still land | An exception, so the saga retries with the same reference | `AccountsGatewayFailClosedTests` |
| Transfers: a timeout after sending, or a 1xx/3xx | `HttpAccountsGateway.cs` | The timeout slipped past the saga's retry; a 3xx read as a refusal | An exception, a retry and, in the end, `NeedsAttention` | `AccountsGatewayFailClosedTests` |
| An old Accounts event whose decimal amount has no exact minor-unit value | `Lab.Accounts.Domain/Upcasters.cs`, `Lab.EventSourcing/Upcasting.cs` | Nothing was converted: a decimal with a fraction of a cent was read and added to the balance | `EventUpcastException` on read; the aggregate does not load and the projection stops at the event without skipping it, until someone compensates ([EVENT-VERSIONING.md](EVENT-VERSIONING.md)) | `MinorUnitsUpcasterTests`, `MinorUnitsUpcastingTests` |
| An EventStoreDB append whose deadline runs out after sending | `Lab.EventSourcing.EventStoreDb/EventStoreDbEventStore.cs`, `Lab.EventSourcing/AggregateExecutor.cs`, `Lab.Web/StoreOutcomeUnknown.cs` | The raw `RpcException` became a 500 even though the event was committed, and the twin copy with the same key got a 409 `idempotency.in_progress` | `AppendOutcomeUnknownException` for `DeadlineExceeded`, `Unavailable`, `Cancelled` while the caller hadn't cancelled, and `Internal` from an unanswered keepalive ping or a broken connection; keyed commands reload and decide again within a budget of their own (2 decisions, a 100 to 1,000 ms wait, an 8 s cap counted from the first unknown outcome), never answer 409 after an unknown outcome, and whatever still escapes answers 503 `store.outcome_unknown` with `Retry-After`, to repeat with the same key ([HOT-ACCOUNT.md](HOT-ACCOUNT.md)) | `AppendOutcomeUnknownTests`, `StoreFaultsTests`, `StoreOutcomeUnknownHttpTests` |
| An EventStoreDB read that goes unanswered | `Lab.EventSourcing.EventStoreDb/EventStoreDbEventStore.cs`, `EventStoreDbSnapshotStore.cs`, `Lab.Web/StoreOutcomeUnknown.cs` | The raw `RpcException` became a 500 | `StoreUnavailableException`, answered as 503 `store.unavailable` with `Retry-After` and a detail that says nothing about a write; after an append with an unknown outcome in the same execution, it becomes the write's 503 `store.outcome_unknown` | `StoreFaultsTests`, `AppendOutcomeUnknownTests`, `StoreOutcomeUnknownHttpTests` |

## Money sums that can't overflow

`Lab.Ledger.Domain`, `Lab.Ledger.Application`, `Lab.Ledger.Infrastructure` and `Lab.Providers` compile with `CheckForOverflowUnderflow`, which means every integer operation in them throws `OverflowException` instead of wrapping around. `Money` already did this with `checked`.

The part that matters is posting. `JournalRules.Apply` works out the balance of every account the journal touches in `Int128`, before anything is written, and refuses the whole journal with `ledger.amount_overflow` when a balance doesn't fit in a `long`. Both `InMemoryJournalStore` and `PostgresJournalStore` use it, and Postgres writes the computed balance under the same `FOR UPDATE` that already guarded overdrafts. A copy between cells is refused whole if Postgres reports an out-of-range value. The trial balance and the cell checksum add up in `Int128`, because balances that each fit in a `long` can still have partial sums that don't.

The tests live in `tests/Unit/Lab.Ledger.Tests/OverflowTests.cs`: a journal that would overflow a wallet is refused and neither the balance nor the journal list changes, a balanced journal whose own lines overflow one account is refused, and three seeded property tests check against exact `Int128` arithmetic (400 random journals near `long.MaxValue` against the store, a thousand `JournalRules.Apply` calls and two thousand `Money` additions and subtractions). The same overflow case runs against Postgres in `PostgresJournalTests`.

## What is not proven

- Stripe, Plaid and the verification webhook aren't wired into any service. For them, failing closed ends at the exception and the metric: there's no ops item because nothing consumes those ports.
- A bank webhook whose reference matches no payout is counted in the metric but opens no item, since there's no way to tell its tenant. If it's about a settled transfer, reconciliation still finds it as `UnknownAtLedger`.
- The orphan reversal is parked in memory, in the same place that already held a clearing arriving before its authorization; if the process restarts, the parked reversal is lost and only the ops item remains.
- A capture the ledger refuses after it passed the earlier checks opens `card.unapplied`, and that is proven against real EventStoreDB and Postgres (see the table). A refused settlement or reversal takes the same path in the code, but no test forces either one.
- The HTTP protocol tests use hand-built responses, not a real bank or the FakeBank under chaos. `BankChaosTests` still passes, but it wasn't extended to unreadable bodies.
- The refused cell copy on overflow is written but not tested.
- Arithmetic outside the ledger and the providers wasn't reviewed line by line. Accounts uses `decimal`, which throws on overflow by design.
