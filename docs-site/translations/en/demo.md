# Ten-minute demo script

<img src="../assets/icons/saga.svg" width="56" align="right" alt="">

Everything here was actually executed. The output shown comes from `make demo`.

## Setup, before you start

```bash
make key                 # cole o valor em PRIVACY_MASTER_KEY no .env, uma vez
make up-checkout up-transfers   # sobe também o BFF; precisa de BFF_SESSION_KEY no .env (openssl rand -base64 48)
make demo                # confirma que está tudo de pé; leva cerca de 9 segundos
```

Keep these open: EventStoreDB at http://localhost:2113 (Stream Browser tab) and, if you ran `make up-all`, the Kafka UI at http://localhost:8080.

## Script

| Time | Topic | What to show | What to say |
|---|---|---|---|
| 0:00 | Opening | The diagram in the README | "Three problems: state that changes, writing to two places, and data that cannot be erased." |
| 1:00 | Event sourcing | `make demo`, block 1. Then the `account-{id}` stream in EventStoreDB | "There is no balance column. The balance is the sum of the events. Repeating the same `Idempotency-Key` does not debit again." |
| 3:00 | Orchestrated saga | Block 2: the transfer to a nonexistent account | "The debit already happened and you cannot undo an event. So the saga writes a reversal. Look at the history: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`." |
| 5:00 | Choreography | Block 3: second order, out of stock | "Six services, none calls another. Inventory publishes `stock.rejected` and Orders cancels on its own. The event is in charge." |
| 6:30 | Dual write | `docs/DUAL-WRITE.md` and the `DualWriteTests` test | "Writing to the database and publishing to Kafka are two writes. If it crashes in between, a message is lost. The outbox writes both in the same transaction. The test kills the process between them and proves nothing is lost." |
| 8:00 | Hardening | Blocks 3 and 4 | "The same `correlation id` shows up in Orders, Inventory, Payments and Invoices. And when the customer is erased, the email disappears from the API, the table and the topic, because the key is gone." |
| 9:30 | Wrap-up | `make test` | "178 tests against real EventStoreDB, MongoDB, Postgres and Kafka. And what was left out is listed in the hardening document." |

## Break it on purpose

These demonstrations are worth more than the happy path:

1. **Kill the orchestrator in the middle of the saga.** The test `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` does this for real and checks that the debit happened only once. To show it live: `dotnet test --filter Killing_the_service`.
2. **Concurrency.** `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals on an account holding 100, exactly three go through.
3. **Dual write.** Run `DualWriteTests` and open the test that reproduces the lost message before showing the outbox fixing it.
4. **Replay.** Delete the read model and rebuild it through replay: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.

## If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| A checkout service does not start | `PRIVACY_MASTER_KEY` is empty | Run `make key` and paste it into `.env` |
| `make demo` hangs on block 3 | Kafka is still starting | Wait 20 seconds and run it again |
| EventStoreDB is slow | amd64 image emulated on an arm64 Mac | Normal, just slower |
| Order stuck in `Pending` | Consumer restarting | Query again in a few seconds |

## What the demo does not prove
- Latency and throughput: nothing was measured. The orchestrator polls every 250 ms when idle.
- Multiple nodes: the lab runs a single node of each component, on purpose.
- The Debezium connector is validated by hand, not by an automated test.
