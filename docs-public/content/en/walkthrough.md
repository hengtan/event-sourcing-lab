---
title: The 12-minute tour
lead: One route through the live demo and the code behind it, in five stops, where every claim points to the test that proves it or to a number that was measured.
sources:
  - README.md
  - docs/REQUISITOS.md
  - docs/FALHAS.md
  - docs/SLO.md
  - clients/web/e2e/tour.spec.ts
links:
  - Failures | failures
  - Requirements | requirements
  - Scope and limits | step:9
---
Use this page when you have twelve minutes and want to see the platform work, then check that what you saw is backed by something you can run. Keep the [live demo](demo) open in one tab and the repository in another. Each stop tells you what to do in the console, then lists the claims it makes, and every claim names either a test, by file and method, or a measured number together with the document that records how it was measured. Each stop also ends with what it doesn't prove, so nothing below reads as more than the evidence behind it.

## 1. The balance is a sum of events (0:00 to 2:00) {#events}

Sign in on the demo, open an account, deposit 150 and withdraw 40. The account events list shows both movements, and the balance you see is the sum of those events rather than a column someone updated. If you open the API reference and repeat the deposit with the same `Idempotency-Key`, you get the original answer back and the balance doesn't move.

| Claim | Evidence |
|---|---|
| A retried deposit with the same key moves the money once | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect` |
| A crash after the append and before the answer still applies once on retry | `tests/Integration/Lab.Accounts.IntegrationTests/CrashedIdempotencyRealInfraTests.cs` `Keyed_writes_retried_after_a_crash_and_the_30_second_reservation_apply_once` |
| Two withdrawals racing on one account never overdraw it | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsPersistenceTests.cs` `Concurrent_withdrawals_over_the_real_event_store_never_overdraw` |
| A lost read model is rebuilt from the event store | `tests/Integration/Lab.Accounts.IntegrationTests/RealInfraTests.cs` `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store` |

This stop does not prove anything about production write volumes, because the demo runs a single EventStoreDB node.

## 2. A transfer that fails halfway (2:00 to 4:30) {#saga}

Open the transfers screen and send 25 to someone else, pasting an account id that doesn't exist. The saga debits the source, fails on the credit and walks back, so the screen ends on "Transfer undone" and the source balance is whole again.

| Claim | Evidence |
|---|---|
| A missing destination fails the pivot and the debit is refunded | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `A_missing_destination_fails_the_pivot_and_the_debit_is_really_refunded` |
| Killing the service mid saga and restarting it debits the source once | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` |
| An unreachable Accounts service is retried and the debit still happens once | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once` |
| A notification outage never reverses money that already moved | `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` `Notification_outage_never_reverses_a_completed_transfer` |

This stop does not prove how many transfers per second the saga sustains, since the only load run was one local machine and is not a capacity claim.

## 3. The ledger always balances (4:30 to 7:00) {#ledger}

On the same account, switch to the ledger view to see money in and money out. Then, in the repository, open the double-entry ledger: every journal sums to zero, the trial balance is a staff route, and a property test drives generated command sequences against a reference model.

| Claim | Evidence |
|---|---|
| A journal that doesn't sum to zero is rejected before it reaches the store | `tests/Unit/Lab.Ledger.Tests/JournalTests.cs` `An_unbalanced_journal_is_refused` |
| The trial balance is staff only and balanced | `tests/Integration/Lab.Ledger.IntegrationTests/LedgerApiTests.cs` `The_trial_balance_is_staff_only_and_balanced` |
| Generated card, hold, payout, retry and restart sequences on Postgres match a reference model | `tests/Unit/Lab.Ledger.Tests/LedgerModelPropertyTests.cs` `The_ledger_on_postgres_behaves_like_the_model` |
| A process killed between reserving the key and answering leaves key and journal together | `tests/Integration/Lab.Ledger.IntegrationTests/DurableIdempotencyTests.cs` `A_process_killed_between_the_reservation_and_the_response_leaves_key_and_journal_together_and_the_retry_completes_once` |
| With every bank fault on at once, no money vanishes and nothing is paid twice | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `With_every_fault_on_no_money_vanishes_and_none_is_paid_twice` |

This stop does not prove anything about a real bank, because the bank behind the ledger is FakeBank, a simulator with programmable faults.

## 4. Break it on purpose (7:00 to 9:30) {#break-it}

Start in the console and try to withdraw more than the balance: the API rejects it for insufficient funds and the balance stays where it was. That is the only fault you can cause from the browser, so then open the [failures](failures) page, pick a row and open the test it names. The rows after the first are the ones that kill processes and brokers for real, and the last one is a live run in which the partner bank was stopped under steady traffic.

| Claim | Evidence |
|---|---|
| A withdrawal larger than the balance is rejected for insufficient funds | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Overdraft_is_422_with_a_problem_document` |
| A crash after saving the row and before publishing loses no message | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `Outbox_saves_the_row_and_the_message_in_one_transaction_so_a_crash_before_publishing_loses_nothing` |
| A crash between publishing and marking the row applies the effect once | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `A_crash_between_publish_and_mark_redelivers_and_the_transactional_inbox_applies_the_effect_once` |
| Killing Kafka for a minute under continuous orders loses nothing and charges once | `tests/Integration/Lab.Checkout.IntegrationTests/BrokerChaosTests.cs` `Killing_the_broker_for_a_minute_under_continuous_orders_loses_nothing_charges_once_and_drains_the_outbox` |
| A payments instance frozen mid charge and resumed never charges twice | `tests/Integration/Lab.Checkout.IntegrationTests/BrokerChaosTests.cs` `A_payments_instance_frozen_mid_charge_and_resumed_as_a_zombie_never_charges_an_order_twice` |
| With the bank stopped, the fast burn alert pages within minutes | Measured: 40% of reconciliation calls returned 503 and the alerts fired in about 2 minutes, in a live run recorded in `docs/SLO.md` |

This stop does not prove behaviour on a three broker cluster with replication, under a network partition or with a real pager, because none of them was ever run.

## 5. Tenants, the browser and the limits (9:30 to 12:00) {#limits}

Open the browser tools on the demo and look at storage: the console holds an opaque cookie and no token. Behind it, the API answers a request for another tenant's account with the same 404 it gives for an account that doesn't exist, so guessing an id confirms nothing. Close on [scope and limits](step:9), which lists what is proven, what is simulated and what is not proven at all.

| Claim | Evidence |
|---|---|
| Another tenant's account answers exactly like one that doesn't exist | `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` `Another_tenants_account_answers_exactly_like_one_that_does_not_exist` |
| An unsafe request needs the CSRF header and an allowed origin | `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` `Unsafe_methods_need_the_custom_header_and_an_allowed_origin` |
| Every route of every service asks for a policy or is a reviewed anonymous route | `tests/Architecture/Lab.ArchitectureTests/EndpointAuthorizationRules.cs` `Every_route_asks_for_a_policy_or_is_a_reviewed_anonymous_route` |
| The test suite is green in a named CI run | Measured: in CI run 49742338893, 4,302 test executions passed, 334 were skipped and none failed, broken down by step in `docs/REQUISITOS.md` |

This stop does not prove a real bank, a real card network, an Azure deployment or production capacity, and the scope and limits page says so for each of them.

## How this page stays true {#stays-true}

A check in CI reads this page in both languages and fails when a quoted file or test method no longer exists, when the method stops being a test, when a measured number no longer appears in the document it cites, when the run counts drift from the requirements page or the README, or when the five stops stop adding up to twelve minutes. Every CI run also records the console part of each stop against the running services and keeps the video as the `tour-video` artifact of the run, made by the spec in `clients/web/e2e/tour.spec.ts`. The recording deposits, withdraws and repeats a deposit with the same key, sends the transfer that comes back undone, opens the ledger view, has an overdraft rejected, checks that every cookie is HttpOnly and that no token sits in browser storage, and then signs in as a customer of another bank and opens the first customer's account, which answers exactly like an account that doesn't exist. The process and broker kills of stop 4 don't happen in the browser, so the video doesn't show them: they run in the integration jobs of the same CI run.
