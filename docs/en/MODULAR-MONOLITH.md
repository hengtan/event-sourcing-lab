# Decision: distributed here, a modular monolith to start a product

This page records why the lab is a set of distributed services, and why a small team starting the same product from scratch should begin with a modular monolith, one schema per module and explicit criteria for pulling a service out. That way, anyone reading the code knows the distribution is the thing being studied, not a recommendation.

Portuguese original: [../MONOLITO-MODULAR.md](../MONOLITO-MODULAR.md)

The repository had no ADR format. This page uses the classic sections (status, context, decision, consequences) and the same logic as the public site's decisions page: the problem, the choice and the price.

## Status

Accepted on 2026-12-14. Nothing in the code changes because of it: it explains a choice that already exists and describes a different one for a different context.

## Context

The lab exists to study the hard parts of a system that moves money, and several of them only show up once there's more than one process and more than one database: the dual write between a database and a broker, the saga that refunds a debit when the credit fails, idempotency at every edge, at-least-once delivery, the consumer that sees a message twice, the projection that lags and scaling on Kafka lag. In a single process with a single transaction most of those problems simply don't happen, so there would be nothing to prove.

That's why the lab has separate services (Accounts, Transfers, Ledger, Identity, the BFF, AgentTools, FakeBank and the six checkout services), each with its own database, talking over HTTP with a service token or over Kafka with an outbox and an inbox. Checkout still keeps its six databases on the same Postgres for convenience, and none of them queries another's ([SAGA-CHECKOUT.md](SAGA-CHECKOUT.md)).

A real product starting with a team of around ten people has a different problem: learning the domain fast and changing its mind cheaply. Microservices scale teams and deployments, not code, and they charge up front in networking, observability, contract versioning and eventual consistency.

## Decision

The lab stays distributed, because that's what it studies. A new product with a small team would start as a modular monolith instead:

1. One process, one repository, one deployment.
2. One module per bounded context (accounts, transfers, ledger, identity, checkout), each with its own domain, application and infrastructure, the same way every lab service is already laid out.
3. One schema per module in the same Postgres. No module reads another module's tables: it calls that module's public port or reacts to one of its events.
4. Boundaries locked by architecture tests, as the lab already does in `tests/Architecture` (`A_service_never_references_another_service`, `Transfers_application_talks_to_accounts_only_through_a_port`), plus a rule that forbids queries across schemas.
5. Events between modules leaving through an outbox in the same database, so that extracting a module later only swaps the transport, not the model.

In that setup a saga-driven transfer becomes a local transaction across two schemas. The double-entry ledger, idempotency by reference and event sourcing for accounts all stay, because they solve money problems, not distribution problems.

## Extraction criteria

A module leaves the monolith when at least one of these signals shows up and has been measured, never in anticipation:

| Signal | How you measure it | Example in this domain |
|---|---|---|
| Different scale | The module needs far more replicas, or a different machine profile, than everything else | The anti-fraud consumers, which in the lab already scale on Kafka lag ([KEDA-SCALING.md](KEDA-SCALING.md)) |
| Different release pace | One team wants to ship several times a day and monolith releases start queueing | Checkout, if the sales rules started changing every week |
| Failure isolation | A failure in the module takes down or slows the money path | A slow bank provider holding the ledger's threads |
| Security or regulatory boundary | The module holds data with different access, audit or certification needs | Identity and the personal data encrypted by `Lab.Privacy` |
| Clear owner | A whole team is dedicated to the module and shared code gets in its way | A payments team with its own on-call rotation, once there is one |

Before extracting, three conditions must already hold: the module no longer reads any table in another schema, it already publishes its events through the outbox, and its public port already has a versioned contract. With those in place, extraction is a change of transport and deployment.

## Consequences

- Readers of the lab need to know the distribution is deliberate. This page and the requirements page say so, and the cost is in plain sight: more processes to start, more contracts to keep and more failure points to watch.
- The modular monolith described here hasn't been built or measured. It's the recommended path for another context, with the lab serving as a reference for each module.
- What the lab proves applies to both designs: the layering, the ports and the architecture tests are the same, and that's what keeps extraction cheap once a criterion shows up.
