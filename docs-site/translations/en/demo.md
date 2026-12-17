# Ten-minute demo script

> There is now a single reference script: [the 12-minute tour](../docs-public/content/en/walkthrough.md), five stops through the live demo where every claim names the test that proves it or a measured number, and a CI check (`docs-public/tests/walkthrough.test.mjs`) fails when a quoted test disappears. This older script, centered on the checkout, stays here as study material.

<img src="../assets/icons/saga.svg" width="56" align="right" alt="">

This script lets you present the lab in ten minutes, from event sourcing to the outbox, with what to show and what to say at each step. Everything here was actually run, and the output shown comes from `make demo`.

## Setup, before you start

```bash
make bootstrap           # writes .env with every required secret; running it again changes nothing
make up-checkout up-transfers   # also starts the BFF
make demo                # confirms everything is up; takes about 9 seconds
```

`make bootstrap` never replaces a secret that's already set, so it also fixes an older `.env` that's missing a newer key. If you want the whole lab instead, with the console open and three seeded banks, `make lab` does it in one command, and `make doctor` tells you what's missing when something refuses to start.

Keep EventStoreDB open at http://localhost:2113 (Stream Browser tab) and, if you ran `make up-all`, the Kafka UI at http://localhost:8080.

## Script

| Time | Topic | What to show | What to say |
|---|---|---|---|
| 0:00 | Opening | The diagram in the README | "There are three problems here: state that changes, writing to two places, and data that can't be erased." |
| 1:00 | Event sourcing | `make demo`, block 1. Then the `account-{id}` stream in EventStoreDB | "There's no balance column, because the balance is the sum of the events. And sending the same `Idempotency-Key` again doesn't debit twice." |
| 3:00 | Orchestrated saga | Block 2: the transfer to an account that doesn't exist | "The debit already happened, and you can't undo an event. So the saga writes a reversal. Look at the history: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`." |
| 5:00 | Choreography | Block 3: the second order, out of stock | "Six services, and none of them calls another. Inventory publishes `stock.rejected` and Orders cancels on its own, which means the event is in charge." |
| 6:30 | Dual write | `docs/DUAL-WRITE.md` and the `DualWriteTests` test | "Writing to the database and publishing to Kafka are two writes, so if the process crashes in between, a message is lost. The outbox writes both in the same transaction, and the test kills the process between them to prove nothing gets lost." |
| 8:00 | Hardening | Blocks 3 and 4 | "The same `correlation id` shows up in Orders, Inventory, Payments and Invoices. And when the customer is erased, the email disappears from the API, the table and the topic, because the key is gone." |
| 9:30 | Wrap-up | `make test` | "That's 178 tests against real EventStoreDB, MongoDB, Postgres and Kafka. What was left out is listed in the hardening document." |

## Break it on purpose

These demonstrations are worth more than the happy path, because they show the system recovering:

1. Kill the orchestrator in the middle of the saga. The test `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` really does this and checks that the debit happened only once. To show it live, run `dotnet test --filter Killing_the_service`.
2. Show concurrency with `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals hit an account holding 100, and exactly three go through.
3. For dual write, run `DualWriteTests` and open the test that reproduces the lost message before you show the outbox fixing it.
4. For replay, delete the read model and rebuild it from the event store: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.

## If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| A checkout service doesn't start | `PRIVACY_MASTER_KEY` is empty | Run `make key` and paste the value into `.env` |
| `make demo` hangs on block 3 | Kafka is still starting | Wait 20 seconds and run it again |
| EventStoreDB is slow | amd64 image emulated on an arm64 Mac | That's normal, it's just slower |
| Order stuck in `Pending` | Consumer restarting | Query again in a few seconds |

## What the demo does not prove
- Latency and throughput weren't measured. When it's idle, the orchestrator polls every 250 ms.
- The lab runs a single node of each component on purpose, so nothing here says anything about multiple nodes.
- The demo services publish the outbox through the relay, not through CDC. The Debezium connector has an automated test in its own containers (`make test-cdc`), but the demo does not register it for you.
