---
title: Failures
lead: The ways the system can break that the lab tests, one row per failure mode, with what it does in response and the test that proves it, grouped by module.
sources:
  - docs/FALHAS.md
  - docs/en/FAILURES.md
links:
  - Requirements | requirements
  - Scope and limits | step:9
---
Use this page to check a claim fast. Every row names a failure, what the system does about it and the test that proves it, by file and method, so you can open the test and run it yourself. The rows are grouped by module and chosen by failure mode rather than by test count, so a module with hundreds of tests still gets a handful of rows, one per way it can break.

## How this page stays true {#stays-true}

Every test named here ran and passed in the reference run, CI run 49742338893 on 16 December 2026, and none of them is among the tests that skip on the runner. The table can't rot quietly either: `docs-public/tests/evidence.test.mjs` reads it in both languages and in both editions, and fails when a quoted file or method no longer exists, when the method stops being a test because it lost its `[Fact]` or `[Theory]` or gained a `Skip`, or when the lists of tests drift apart. So renaming or deleting a test without fixing this page turns the docs check red.

## Accounts {#accounts}

| Failure | Response | Test |
|---|---|---|
| A client retries a deposit with the same `Idempotency-Key` | The original response comes back and the money moves once | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect` |
| The same key comes back with a different body | 422, and the balance and the stream stay as they were | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Reusing_an_idempotency_key_with_another_payload_is_422` |
| The retry arrives while the first attempt is still running | 409 with `Retry-After`, and the second attempt opens nothing | `tests/Integration/Lab.Accounts.IntegrationTests/IdempotencyInProgressTests.cs` `A_key_still_in_progress_answers_409_with_retry_after` |
| The process crashes after the append and before it responds | The retry finds what the first attempt wrote and applies it once | `tests/Integration/Lab.Accounts.IntegrationTests/CrashedIdempotencyRealInfraTests.cs` `Keyed_writes_retried_after_a_crash_and_the_30_second_reservation_apply_once` |
| Two withdrawals race on one account in EventStoreDB | The expected revision lets one win at a time, so the balance never goes below zero | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsPersistenceTests.cs` `Concurrent_withdrawals_over_the_real_event_store_never_overdraw` |
| A withdrawal asks for more than the balance | 422 with a problem document | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Overdraft_is_422_with_a_problem_document` |
| A customer asks for an account of another tenant | 404, identical to the response for an account that doesn't exist | `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` `Another_tenants_account_answers_exactly_like_one_that_does_not_exist` |
| Redis is unreachable | Balance reads fall back to the read model with no error | `tests/Integration/Lab.Accounts.IntegrationTests/RedisHotPathTests.cs` `With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local` |
| The projection stops while a client waits to read its own write | 409 `projection.behind` with `Retry-After` at the bound, and reads resume when the projection does | `tests/Integration/Lab.Accounts.IntegrationTests/ReadYourWritesTests.cs` `A_stopped_projection_answers_409_with_retry_after_at_the_bound_and_serves_again_once_it_resumes` |
| The read model is lost | It's rebuilt from the event store and matches what was there | `tests/Integration/Lab.Accounts.IntegrationTests/RealInfraTests.cs` `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store` |

## Transfers {#transfers}

| Failure | Response | Test |
|---|---|---|
| The source account doesn't have the money | The first step rejects it, so there's nothing to undo | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Insufficient_funds_is_refused_by_the_first_step_so_there_is_nothing_to_undo` |
| The destination doesn't exist | The pivot fails and the debit is refunded to the source | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `A_missing_destination_fails_the_pivot_and_the_debit_is_really_refunded` |
| The service is killed in the middle of a saga | After the restart the transfer finishes and the source is debited once | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` |
| Accounts is unreachable during a step | The step is retried with the same key and the debit still happens once | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once` |
| More transfers are open than the cap allows | 503 for the new one, while a repeated key still gets its original transfer | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Past_the_cap_on_open_transfers_a_new_one_is_refused_with_503_and_a_repeated_key_still_returns_the_original` |
| Notifications are down after the money moved | The money stays moved and the transfer is flagged for attention, never reversed | `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` `Notification_outage_never_reverses_a_completed_transfer` |
| Someone presents a forged waiting room token | The token is rejected and the line can't be skipped | `tests/Integration/Lab.Transfers.IntegrationTests/TransferWaitingRoomTests.cs` `A_forged_token_is_refused_and_the_status_endpoint_needs_the_header` |
| Someone other than the owner looks up a receipt code | 404, so the code doesn't confirm that the transfer exists | `tests/Integration/Lab.Transfers.IntegrationTests/TransferReceiptTests.cs` `Only_the_owner_in_its_tenant_can_look_a_code_up_and_everyone_else_gets_404` |

## Ledger {#ledger}

| Failure | Response | Test |
|---|---|---|
| A journal doesn't sum to zero | It's rejected when it's built, so it never reaches the store | `tests/Unit/Lab.Ledger.Tests/JournalTests.cs` `An_unbalanced_journal_is_refused` |
| A journal would push a balance past 64 bits | The whole journal is rejected and nothing is persisted | `tests/Unit/Lab.Ledger.Tests/OverflowTests.cs` `A_journal_that_would_overflow_a_wallet_is_refused_and_nothing_is_persisted` |
| The bank times out, duplicates and reorders, all at once | No money vanishes and nothing is paid twice | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `With_every_fault_on_no_money_vanishes_and_none_is_paid_twice` |
| The bank times out after it already did the work | The retry finds the bank transfer and never creates a second one | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `A_timeout_after_the_bank_did_the_work_never_creates_a_second_transfer` |
| The bank responds with something that isn't a definite outcome | The money stays held and an ops item is opened, never a success or a rejection | `tests/Unit/Lab.Ledger.Tests/FailClosedTests.cs` `An_answer_that_is_not_a_definite_outcome_keeps_the_money_held_and_opens_an_ops_item` |
| A webhook arrives without a valid signature | It's rejected and moves no money | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `A_webhook_without_a_valid_signature_is_refused`, `A_forged_settlement_moves_no_money` |
| The bank is down | The breaker opens, the ledger stops calling it and recovers once the bank is back | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `A_bank_that_is_down_opens_the_breaker_and_the_ledger_stops_calling_it_then_recovers` |
| The bank of one tenant fails | Only that tenant's breaker opens, and the other tenant keeps paying out | `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs` `A_failing_bank_for_tenant_uk_opens_only_its_own_breaker_and_tenant_us_keeps_paying_out` |
| A settlement webhook is lost | Reconciliation opens an item with an owner, and it closes itself when the webhook finally arrives | `tests/Integration/Lab.Ledger.IntegrationTests/ReconciliationApiTests.cs` `A_lost_webhook_is_found_worked_by_a_person_and_heals_when_the_webhook_finally_arrives` |
| A capture and a reverse race on one card payment | Exactly one of them wins, and the other authorization on the same hold account is left untouched | `tests/Unit/Lab.Ledger.Tests/CardRaceTests.cs` `Capture_and_reverse_racing_never_touch_another_authorization_on_the_same_hold_account` |
| The process dies between reserving the key and responding | Key and journal are committed together, and the retry completes once | `tests/Integration/Lab.Ledger.IntegrationTests/DurableIdempotencyTests.cs` `A_process_killed_between_the_reservation_and_the_response_leaves_key_and_journal_together_and_the_retry_completes_once` |

## Identity {#identity}

| Failure | Response | Test |
|---|---|---|
| A refresh token that was already spent is presented again | The whole token family is revoked, the newest token included | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` `Reusing_a_spent_token_over_http_revokes_the_family_counts_the_metric_and_the_newest_token_dies_too` |
| Two refreshes race with the same token | Exactly one wins | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` `Concurrent_refreshes_with_the_same_token_over_http_let_exactly_one_win` |
| The refresh store is down | A server error, never an accepted refresh | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` `When_the_refresh_store_is_down_the_answer_is_a_server_error_never_an_acceptance` |
| The revocation list can't be read | The token is not trusted | `tests/Integration/Lab.Identity.IntegrationTests/RevocationTests.cs` `When_the_revocation_list_is_unavailable_the_token_is_not_trusted` |
| Someone signs in with an unknown e-mail or a wrong password | The same status and body in both cases, so e-mails can't be probed | `tests/Integration/Lab.Identity.IntegrationTests/RateLimitTests.cs` `An_unknown_email_and_a_wrong_password_give_the_same_status_and_body` |
| Sign-in attempts go past the per-address limit | 429 with `Retry-After` and a problem body | `tests/Integration/Lab.Identity.IntegrationTests/RateLimitTests.cs` `Login_returns_429_with_retry_after_and_a_problem_body_after_the_limit` |
| An untrusted caller sends `X-Forwarded-For` | The header is ignored, so nobody dodges the limit or frames another address | `tests/Integration/Lab.Identity.IntegrationTests/RateLimitTests.cs` `X_forwarded_for_from_an_untrusted_caller_cannot_dodge_or_frame_another_address` |
| A burst of sign-ins exceeds what password hashing can take | 503 with `Retry-After`, never a 500 | `tests/Integration/Lab.Identity.IntegrationTests/HashingGateTests.cs` `A_burst_of_sign_ins_past_the_gate_gets_503_with_retry_after_and_never_a_500` |
| A token is signed with HS256 over the public key, with `none` or with the shared key for a customer | Every one of them is rejected | `tests/Integration/Lab.Identity.IntegrationTests/JwksRotationTests.cs` `Hs256_signed_with_the_public_key_none_and_a_shared_key_customer_token_are_all_refused` |
| The password pepper is missing outside development | The service won't start | `tests/Integration/Lab.Identity.IntegrationTests/PasswordHashingConfigurationTests.cs` `Outside_development_a_missing_pepper_stops_the_service` |

## Checkout {#checkout}

| Failure | Response | Test |
|---|---|---|
| An item is out of stock | The order is cancelled by event and nothing is charged | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Out_of_stock_cancels_the_order_by_event_and_nothing_is_charged` |
| The payment is declined | The order is cancelled and the stock reservation is compensated | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `A_declined_payment_cancels_the_order_and_the_reservation_is_compensated` |
| A retryable step fails twice | The third try succeeds and the paid order isn't cancelled | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `A_retryable_step_that_fails_twice_succeeds_on_the_third_try_without_cancelling_the_paid_order` |
| The client retries the order with the same key | One order and one reservation | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Retrying_the_request_with_the_same_idempotency_key_creates_one_order_and_reserves_once` |
| Two orders race for the last unit | Exactly one completes | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Two_orders_racing_for_the_last_unit_complete_exactly_one` |
| The invoice event arrives before the payment event | The order still completes, and the late payment event changes nothing | `tests/Unit/Lab.Checkout.Tests/OrderSagaOrderingTests.cs` `The_invoice_arriving_before_the_payment_event_still_completes_the_order_and_the_late_payment_event_changes_nothing` |
| A customer asks to erase their personal data | The key is destroyed, so the e-mail can't be read in the topic, the tables or the API | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api` |

## BFF {#bff}

| Failure | Response | Test |
|---|---|---|
| A write comes without the CSRF header or from an origin that isn't allowed | It's rejected before it reaches a service | `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` `Unsafe_methods_need_the_custom_header_and_an_allowed_origin` |
| The session store is down | Every route returns 503 and no upstream is called | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs` `With_the_session_store_down_every_route_is_503_and_no_upstream_is_ever_called` |
| Thirty requests arrive on a token about to expire | Exactly one refresh happens | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs` `Thirty_concurrent_requests_on_an_expiring_token_cause_exactly_one_refresh` |
| Identity rejects the refresh | The session ends with `session_expired` and the cookie is cleared | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs` `A_rejected_refresh_ends_the_session_with_session_expired_and_clears_the_cookie` |
| A service is slow or unreachable | 504 for the slow one and 502 for the unreachable one | `tests/Integration/Lab.Bff.IntegrationTests/ProxyTests.cs` `A_slow_upstream_is_a_504_and_an_unreachable_one_is_a_502` |
| A path carries encoded traversal | It never reaches a service | `tests/Integration/Lab.Bff.IntegrationTests/ProxyTests.cs` `Encoded_traversal_in_the_path_never_reaches_an_upstream` |
| A body goes over the size limit | 413 before anything is forwarded | `tests/Integration/Lab.Bff.IntegrationTests/ProxyTests.cs` `A_body_over_the_limit_is_413_before_anything_is_forwarded` |

## Platform {#platform}

| Failure | Response | Test |
|---|---|---|
| The process dies after saving the row and before publishing | The outbox saved the message in the same transaction, so nothing is lost | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `Outbox_saves_the_row_and_the_message_in_one_transaction_so_a_crash_before_publishing_loses_nothing` |
| The relay crashes between publishing and marking the row | The message is delivered again and the transactional inbox applies the effect once | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `A_crash_between_publish_and_mark_redelivers_and_the_transactional_inbox_applies_the_effect_once` |
| A message fails on every attempt | It goes to the dead letter topic and doesn't block the next one | `tests/Integration/Lab.Messaging.IntegrationTests/KafkaTests.cs` `A_poison_message_goes_to_the_dead_letter_topic_and_does_not_block_the_next_one` |
| A message lands in a dead letter topic | It becomes an ops item that never exposes its payload | `tests/Integration/Lab.Ledger.IntegrationTests/OpsInfraTests.cs` `A_message_that_landed_in_a_dead_letter_topic_becomes_an_item_and_never_exposes_its_payload` |
| Consumers join, leave and are killed with SIGKILL during a backlog | Every effect is applied once and in revision order per account | `tests/Integration/Lab.Messaging.IntegrationTests/KafkaOrderingAndRebalanceTests.cs` `A_backlog_survives_members_joining_leaving_and_being_killed_with_every_effect_applied_once_and_in_revision_order` |
| The event store commits an append but the response is lost | The reload finds the event and the command is saved once | `tests/Unit/Lab.BuildingBlocks.Tests/AppendOutcomeUnknownTests.cs` `With_the_keyed_policy_an_append_committed_but_unanswered_is_found_on_reload_and_saved_once` |
| A stand-in replica is killed under load behind the gateway | No read and no keyed write fails | `tests/Integration/Lab.Gateway.IntegrationTests/GatewayTests.cs` `Killing_a_replica_under_load_fails_no_read_and_no_keyed_write` |
| The shared rate limit store is down | A closed route returns 503 with `Retry-After`, and a local route falls back to the per-replica limit | `tests/Unit/Lab.BuildingBlocks.Tests/DistributedRateLimitTests.cs` `With_the_store_down_a_closed_route_is_a_503_that_did_nothing_while_a_local_write_still_runs`, `With_the_store_down_a_local_route_falls_back_to_the_per_replica_limit` |
| An AI agent tries to write through the ledger tools | The reader rejects the write, and the tools only ever issue GET | `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs` `The_reader_refuses_to_write_even_if_asked`, `The_tools_only_ever_issue_GET_requests_to_the_ledger` |

## What this page doesn't cover {#not-covered}

- A broker outage and a zombie member of a consumer group were never rehearsed. The rebalance row above covers members that join, leave cleanly or die with SIGKILL.
- The Debezium outbox tests and the alert routing and Loki tests exist, but they skip on the CI runner because the runner doesn't start Kafka Connect, Alertmanager or Loki, so they're left out of this table.
- Every bank failure in the Ledger rows is played by FakeBank, a simulator with programmable faults. No row is proven against a real bank.
- Everything runs on one node. Losing a machine, a disk or a region was never tested.
- The ledger property test runs generated sequences against a reference model, but it never kills a process in the middle of a command.
