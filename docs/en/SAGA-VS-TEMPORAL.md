# The lab's saga engine versus Temporal

This page puts side by side what the lab's own saga engine already does, checked against the code, what a durable workflow engine like Temporal would add, and the point where switching would pay off. It answers "why not just use Temporal?" without building anything.

Portuguese original: [../SAGA-VS-TEMPORAL.md](../SAGA-VS-TEMPORAL.md)

## What the engine already has

The engine lives in `src/BuildingBlocks/Lab.Sagas` (about 300 lines) and `Lab.Sagas.Postgres`, and today it runs a single saga, the transfer (`TransferSaga`: debit the source, credit the destination, notify the participants).

| Capability | How the code does it | Proof |
|---|---|---|
| Persisted state | `SagaOrchestrator` saves the instance after every transition, in the Postgres `sagas` table, with an optimistic version (`UPDATE ... WHERE version = @expected`) | `PostgresSagaStateStore` |
| Resume after a crash | There's no separate recovery path: `SagaRunnerService` lists the open sagas (`ListOpenAsync`) and calls `ResumeAsync`, which carries on from the last saved step | `A_crashed_runner_resumes_without_repeating_finished_steps` (unit), `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` (integration) |
| Compensation | A failure before the pivot undoes the earlier steps in reverse order, with retries; if compensation runs out of attempts too, the saga parks in `NeedsAttention` | `Pivot_failure_compensates_earlier_steps_in_reverse`, `Compensation_is_retried_and_parks_the_saga_when_it_keeps_failing` |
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
- Operator tooling. A saga in `NeedsAttention` just sits there with no endpoint to retry, skip or compensate it, and there's no search across sagas and no screen showing their history.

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

Until then, the cheapest gaps can be closed inside the engine itself: a deadline per step, the wait between attempts stored in a Postgres schedule like the one the holds use, and a definition version saved on every instance.
