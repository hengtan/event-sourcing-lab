<img src="../../assets/icons/orchestrator.svg" width="56" align="right" alt="">

# Orchestration and choreography, measured in the same lab

Portuguese original: [../ORQUESTRACAO-VS-COREOGRAFIA.md](../ORQUESTRACAO-VS-COREOGRAFIA.md)

> **In plain words**
>
> - Two ways to run a multi-step business process across services: one coordinator that tells everyone what to do (orchestration), or services that just react to each other's announcements (choreography).
> - This lab runs both for real: the money transfer is orchestrated, the checkout is choreographed. The comparison below points to a test for each claim.
> - Neither is free. The document lists what each style costs, a rule of thumb for choosing, and says clearly that speed was not measured, only correctness.

Both styles exist here, running. The **transfer** is orchestrated (`Lab.Transfers.Host`, one service that drives the saga). The **checkout** is choreographed (six services that only exchange events). Each claim below points to the test that supports it.

## Side by side

| Question | Orchestration (transfer) | Choreography (checkout) |
|----------|------------------------------|------------------------|
| **Where is the flow?** | In one place: `TransferSaga.Define`, three steps in order. | Nowhere. It is spread across six sets of consumers. Only [SAGA-CHECKOUT.md](SAGA-CHECKOUT.md) and the tests describe it. |
| **Which step is it at?** | `GET /transfers/{id}` returns the status, the failure reason and the full history. One call. | You have to ask Orders, Payments, Invoices and Notifications. The test `Happy_flow_...` makes exactly four queries. |
| **Who knows whom?** | The orchestrator knows the Accounts API (`HttpAccountsGateway`). Accounts does not know Transfers exists. Coupling in one direction. | Nobody knows anybody. Only the event contract is shared. |
| **Adding a step** | Edit the saga definition, in one file. | Create a new consumer, without touching the others. Antifraud joined this way (`Antifraud_joins_late_...`). |
| **Single point of failure** | The Transfers service. If it goes down, no transfer advances. | There is no central driver. The shared dependency is Kafka. |
| **Crash in the middle** | The saga is in Postgres. On startup, the runner continues from the last step. Test `Killing_the_service_mid_saga_...`: the debit happens once. | Each consumer commits inbox, effect and events together. The message comes back and is reprocessed without duplication (`Retrying_the_request_...`). |
| **Compensation** | One central, explicit order: the cursor undoes from the last step to the first. Test `A_missing_destination_...`: the statement shows the `transfer-out` and the refund. | Each service reacts on its own to the failure event. `payment.declined` is consumed by Orders **and** Inventory, with no order between them. |
| **Retry** | One central policy (`SagaRetryPolicy`) per step. | One retry per consumer, plus a dead letter topic. |
| **Debugging** | History and state in one table. | Following one order across six databases and six topics. This is the cost the video points out. Phase 6 adds a correlation id. |

## What orchestration really costs

- **The orchestrator becomes the owner of the knowledge.** It knows that the credit comes after the debit and what to undo. If that knowledge grows without discipline, it becomes the god service from the slide.
- **Coupling to the other side's protocol.** `HttpAccountsGateway` translates a business refusal (422, 404) into a step failure and an infrastructure error (5xx) into an exception for retry. Getting this boundary wrong makes the saga refund money that never left. That is why it is the only class that knows how Accounts answers.
- **One more process to operate** and keep alive.

## What choreography really costs

- **The flow is implicit.** Whoever reads one service does not see the process. Whoever changes an event breaks consumers they do not know exist.
- **Compensation without coordination.** It works because each compensation is independent (returning stock does not depend on cancelling the order). If one depended on the other, choreography would not be enough.
- **Only eventual consistency**, visible to the customer: `POST /orders` returns `Pending`.

## How to choose

| If... | Prefer |
|-------|---------|
| The process has a strict order, few steps and chained compensation (money leaving one account and entering another) | **Orchestration** |
| You need to answer "where is this operation?" for the customer or for support | **Orchestration** |
| Many teams, many reactors to the same fact, and new services always joining | **Choreography** |
| Each reaction is independent and can fail without affecting the others | **Choreography** |
| The flow has grown and nobody can draw it from memory | Reassess: it probably already calls for an orchestrator or, at least, a living map |

The two can coexist, as here: the checkout could trigger an orchestrated transfer to refund a payment without either style needing to know about the other.

## What was NOT measured

There is no latency or throughput benchmark. The orchestration runner polls every 250 ms when idle, which adds latency that choreography, driven by events, does not have. Any performance comparison would require measuring, and this lab measures correctness, not speed.
