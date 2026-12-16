# The lab's saga engine versus Temporal

This page puts side by side what the lab's own saga engine already does, checked against the code, what a durable workflow engine like Temporal would add, and the point where switching would pay off. It answers "why not just use Temporal?" without building anything.

Portuguese original: [../SAGA-VS-TEMPORAL.md](../SAGA-VS-TEMPORAL.md)

## What the engine already has

The engine lives in `src/BuildingBlocks/Lab.Sagas` (about 300 lines) and `Lab.Sagas.Postgres`, and today it runs a single saga, the transfer (`TransferSaga`: debit the source, credit the destination, notify the participants).

| Capability | How the code does it | Proof |
|---|---|---|
| Persisted state | `SagaOrchestrator` saves the instance after every transition, in the Postgres `sagas` table, with an optimistic version (`UPDATE ... WHERE version = @expected`) | `PostgresSagaStateStore` |
| Resume after a crash | There's no separate recovery path: `SagaRunnerService` lists the open sagas (`ListOpenAsync`) and calls `ResumeAsync`, which carries on from the last saved step | `A_crashed_runner_resumes_without_repeating_finished_steps` (unit), `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` (integration) |
| Compensation | A clear refusal before the pivot undoes the earlier steps in reverse order, with retries; if compensation runs out of attempts too, the saga parks in `NeedsAttention` | `Pivot_failure_compensates_earlier_steps_in_reverse`, `Compensation_is_retried_and_parks_the_saga_when_it_keeps_failing` |
| Unknown outcome | When every attempt at a compensable step or at the pivot ends in an exception (a timeout, a dropped connection), nobody knows whether the effect happened. The saga parks in `NeedsAttention` with `{step}:outcome_unknown` in its history and compensates nothing: a blind refund would pay the money out twice if the credit had landed, and ending as compensated would lose the debit | `A_pivot_whose_outcome_stays_unknown_parks_without_undoing_anything_and_a_resume_runs_it_again_with_the_same_key`, `A_first_step_whose_outcome_stays_unknown_parks_as_unsettled_because_it_may_have_landed` (unit), `A_credit_that_landed_but_never_answered_parks_without_a_refund_and_a_resume_completes_it_without_crediting_twice` (integration) |
| Manual resume and compensation | `ResumeParkedAsync` carries on from the saved point (from the cursor, if the saga parked while compensating). `CompensateParkedAsync` only takes a saga that parked while compensating, and carries on from its cursor; a saga parked on a forward step is refused, with `saga.past_pivot` past the pivot and `saga.outcome_unknown` before it. No compensation is safe while the outcome is unknown, because leaving the step alone loses a debit that landed, and undoing it refunds money that may never have left or pays out twice on a credit that already arrived. Only running the step again with the same key finds out what happened, so the resume decides. Both accept only a parked saga (`saga.not_parked`) and reuse the same idempotency key per step | `A_parked_compensation_resumes_from_its_cursor_and_finishes_once`, `A_saga_parked_past_its_pivot_resumes_forward_and_refuses_a_compensation`, `A_saga_parked_with_an_unknown_outcome_refuses_a_forced_compensation_and_stays_parked_until_a_resume_settles_it`, `Only_a_parked_saga_can_be_resumed_or_compensated_by_hand` (unit), `A_forced_compensation_is_refused_while_a_credit_outcome_is_unknown_and_a_resume_settles_it_without_paying_twice` (integration) |
| Attention queue | Every parked transfer becomes an item with its step, its reason, the amount at risk in minor units, an owner and a deadline (4 h with money at risk, 24 h without), modelled on the ledger's queue. Staff assign, resume or compensate it through `/ops/transfers`, with an `Idempotency-Key`, tenant scoping and an audit trail, and a resume or a compensation needs a reason. Repeating a key returns the first answer, assignments included, so a late retry of an old assignment never takes the item back from whoever owns it now; the item closes on its own once the transfer finishes | `A_transfer_whose_credits_are_refused_for_good_parks_with_its_exact_amount_and_a_resume_finishes_it_exactly_once`, `Only_staff_of_the_transfer_tenant_see_or_release_it_and_the_audit_trail_names_who_acted`, `An_assignment_is_recorded_and_a_retry_of_an_old_one_replays_its_answer_without_taking_the_item_back` |
| Money in transit | `GET /ops/transfers/in-transit` adds up the debits that have neither reached their destination nor come back, per currency and per age bucket, and the `lab_saga_parked` and `lab_saga_unsettled_oldest_age_seconds` gauges feed two alerts that stay on for as long as money is stuck | `Money_in_transit_counts_debits_that_have_neither_landed_nor_come_back_per_currency_and_age`, `A_debit_that_landed_but_never_answered_counts_as_money_in_transit_and_a_resume_completes_the_transfer_once`, `infra/observability/tests/alerts_test.yml` |
| Step kinds | `SagaDefinition.Create` rejects a definition outside the compensable, pivot, retryable order; a retryable step that fails never undoes the saga | `Definition_enforces_compensable_pivot_retryable_order`, `Retryable_failure_after_the_pivot_never_undoes_the_saga` |
| Idempotency per step | `SagaStepContext.IdempotencyKey` is `{SagaId}:{StepName}`, the same on every retry and every resume, and Accounts doesn't repeat the effect | `An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once` |
| Retry with backoff | `SagaRetryPolicy.Exponential`, 5 attempts starting at 100 ms by default (`Transfers:RetryAttempts`) | `Retryable_step_recovers_after_transient_failures` |
| Two runners without corruption | Every save checks the version; the loser gets `SagaConcurrencyException` and backs off | `SagaRunnerService` |
| Visibility | A timestamped history of every step (`Timeline`), `GET /transfers/{id}`, SSE on `/transfers/{id}/stream`, a span per step and metrics per step and per finished saga | `TransferStreamTests`, `The_credit_names_the_source_as_counterparty_and_every_step_is_timestamped_in_order` |
| Per-tenant cap | `CountOpenAsync` counts a tenant's open sagas, and above the cap `POST /transfers` answers 503 | `Past_the_cap_on_open_transfers_a_new_one_is_refused_with_503_and_a_repeated_key_still_returns_the_original` |

## What the engine doesn't have

- Timeouts. The engine has no deadline of its own, per step or per saga: a step only ends when the call returns or throws, and the limit comes from the HTTP client. A saga that waits forever goes unnoticed by the engine.
- Durable timers. The wait between attempts is an in-memory `Task.Delay`. If the process dies during the wait, the resume repeats the step with the attempt count back at zero, which means the retry doesn't survive a crash, only the step does. There's also no way to say "wait three days, then continue", which is what a settlement deadline would need.
- External signals. A saga can't pause until something outside happens, such as a bank confirmation; it only calls and waits for the answer.
- Workflow versioning. An instance stores the index of its next step (`NextStep`) and its context as JSON. Reordering the steps or changing the shape of `TransferContext` while sagas are in flight makes them resume at the wrong step or fail to read their context, and nothing in the engine stops that.
- Complete operator tooling. A parked saga now has an owner, a deadline and buttons to resume or compensate it, but there's no "skip this step", no search across sagas of other kinds and no screen showing all their histories. The queue belongs to transfers, and a second saga would need its own.

It's worth noting that the lab already solves a durable timer elsewhere: a fund hold's expiry in the ledger is a row in a Postgres schedule, picked up by a worker with `FOR UPDATE SKIP LOCKED` ([LEDGER.md](LEDGER.md)). The pattern exists, it just isn't in the saga engine.

## What Temporal would bring

- Durable timers. A `workflow.Sleep` of minutes or months survives any crash, because the timer lives in the Temporal server, not in your process.
- First-class timeouts per activity (schedule to start, start to close, heartbeat) and per workflow, with activity retries tracked by the server, so the attempt count survives a crash.
- Signals and queries, to pause a workflow until an outside event arrives and to ask for its state without reading the database.
- Workflow versioning (`GetVersion` and worker build versioning), which lets you change the code while executions are in flight without breaking them.
- Visibility: the full event history of every execution, search by attributes, a web UI and the option to reset an execution to an earlier point.

The price is real too. Temporal is one more cluster to run (the server and its database), or a paid service, workflow code has to be deterministic because it's replayed from history, and the saga logic now depends on the SDK. It also replaces nothing that protects the money: idempotency in Accounts, the expected revision and the zero-sum ledger are all still needed, because Temporal delivers an activity at least once as well.

## When to switch

The home-grown engine is enough while sagas stay few, short (seconds) and free of long waits, which is the case for transfers. Switching starts to pay off once at least one of these shows up:

1. A flow that waits hours or days, such as settlement, chargebacks or onboarding with a manual review, and would need a durable timer.
2. A flow that waits for an outside event halfway through, such as the bank webhook confirming a payout.
3. Frequent changes to saga definitions while executions are in flight, which would call for versioning.
4. More than a handful of saga types, when the lack of search, a UI and operator tooling starts costing hours of on-call time.

## The gap the attention queue closed

Until this change, the docs said a transfer with an unknown outcome "parks in `NeedsAttention`", but the engine didn't do that. A pivot that ran out of attempts on exceptions refunded the source, and a debit in the same situation ended as `Compensated` with no refund at all. In the first case the money could go out twice, if the credit had landed and only its answer was lost; in the second, it vanished. Both cases now park the saga without undoing anything, and the queue item shows the exact amount. Whoever resumes repeats the step with the same key, and Accounts returns the stored result instead of applying it again. Forcing the compensation at that point is refused with `saga.outcome_unknown`. The first version of the queue accepted it, so an unanswered debit ended as `Compensated` with no refund while a credit that had landed got a refund on top, which brought both old holes back. Now only a resume gets a transfer out of that state, and the step's real outcome decides whether the transfer completes or compensates.

Until then, the cheapest gaps can be closed inside the engine itself: a deadline per step, the wait between attempts stored in a Postgres schedule like the one the holds use, and a definition version saved on every instance.
