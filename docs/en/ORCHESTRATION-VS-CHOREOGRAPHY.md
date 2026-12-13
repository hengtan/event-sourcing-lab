<img src="../../assets/icons/orchestrator.svg" width="56" align="right" alt="">

# Orchestration and choreography, measured in the same lab

Portuguese original: [../ORQUESTRACAO-VS-COREOGRAFIA.md](../ORQUESTRACAO-VS-COREOGRAFIA.md)

> **In plain words**
>
> - There are two ways to run a multi-step business process across services: one coordinator tells everyone what to do (orchestration), or services just react to each other's announcements (choreography).
> - This lab runs both for real: the money transfer is orchestrated and the checkout is choreographed. The comparison below points to a test for each claim.
> - Neither is free. The document lists what each style costs, gives a rule of thumb for choosing, and says plainly that only correctness was measured, not speed.

Use this page to compare the two saga styles side by side in the same codebase and walk away with a way to choose between them. Both are here and running: the **transfer** is orchestrated (`Lab.Transfers.Host`, one service that drives the saga), while the **checkout** is choreographed (six services that only exchange events). Each claim below points to the test that backs it.

## Side by side

| Question | Orchestration (transfer) | Choreography (checkout) |
|----------|------------------------------|------------------------|
| **Where is the flow?** | In one place: `TransferSaga.Define`, three steps in order. | Nowhere, because it's spread across six sets of consumers. Only [SAGA-CHECKOUT.md](SAGA-CHECKOUT.md) and the tests describe it. |
| **Which step is it at?** | `GET /transfers/{id}` returns the status, the failure reason and the full history in a single call. | You have to ask Orders, Payments, Invoices and Notifications. The test `Happy_flow_...` makes exactly four queries. |
| **Who knows whom?** | The orchestrator knows the Accounts API (`HttpAccountsGateway`), but Accounts doesn't know Transfers exists, so the coupling runs in one direction only. | Nobody knows anybody, and only the event contract is shared. |
| **Adding a step** | You edit the saga definition, in one file. | You create a new consumer without touching the others. That's how Antifraud joined (`Antifraud_joins_late_...`). |
| **Single point of failure** | The Transfers service: if it goes down, no transfer advances. | There's no central driver, and the shared dependency is Kafka. |
| **Crash in the middle** | The saga lives in Postgres, so on startup the runner picks up from the last step. In the test `Killing_the_service_mid_saga_...`, the debit happens once. | Each consumer commits inbox, effect and events together. The message comes back and is reprocessed without duplication (`Retrying_the_request_...`). |
| **Compensation** | One central, explicit order: the cursor undoes from the last step to the first. In the test `A_missing_destination_...`, the statement shows the `transfer-out` and the refund. | Each service reacts to the failure event on its own. `payment.declined` is consumed by Orders **and** Inventory, with no order between them. |
| **Retry** | One central policy (`SagaRetryPolicy`) per step. | One retry per consumer, plus a dead letter topic. |
| **Debugging** | History and state sit in one table. | You follow one order across six databases and six topics. That's the cost the video points out, which is why Phase 6 adds a correlation id. |

## What orchestration really costs

- The orchestrator becomes **the owner of the knowledge**. It knows the credit comes after the debit and what to undo when something fails. If that knowledge grows without discipline, it turns into the god service from the slide.
- It's **coupled to the other side's protocol**. `HttpAccountsGateway` translates a business refusal (422, 404) into a step failure and an infrastructure error (5xx) into an exception for retry. Get this boundary wrong and the saga refunds money that never left, which is why it's the only class that knows how Accounts answers.
- It's **one more process** to operate and keep alive.

## What choreography really costs

- **The flow is implicit**. If you read one service, you don't see the process, and if you change an event, you break consumers you don't know exist.
- **Compensation happens without coordination**. This works because each compensation is independent (returning stock doesn't depend on cancelling the order). If one depended on the other, choreography wouldn't be enough.
- **Consistency is only eventual**, and the customer sees it: `POST /orders` returns `Pending`.

## How to choose

| If... | Prefer |
|-------|---------|
| The process has a strict order, few steps and chained compensation (money leaving one account and entering another) | **Orchestration** |
| You need to answer "where is this operation?" for the customer or for support | **Orchestration** |
| There are many teams, many reactors to the same fact, and new services joining all the time | **Choreography** |
| Each reaction is independent and can fail without affecting the others | **Choreography** |
| The flow has grown and nobody can draw it from memory | Reassess: it probably already calls for an orchestrator or, at least, a living map |

The two can coexist, as they do here. The checkout could trigger an orchestrated transfer to refund a payment without either style needing to know about the other.

## What was NOT measured

There's no latency or throughput benchmark. The orchestration runner polls every 250 ms when idle, which adds latency that event-driven choreography doesn't have. Any performance comparison would require measuring, and this lab measures correctness, not speed.
