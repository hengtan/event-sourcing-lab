# Documentation index

Use this page to find any document in `docs/` by theme, with a short note on what each one covers. English documents live in this folder and the Portuguese ones one level up in `docs/`, so every row links the English version first and the Portuguese one next to it, and a row marked (PT) exists only in Portuguese. If you'd rather read on a site, the public docs are at https://lab.mocktstudio.com/docs/.

Portuguese version: [../README.md](../README.md).

## Where to start

| You have | Read, in this order |
|---|---|
| **First** | [Requirements](../../docs-site/translations/en/requisitos.md) ([PT](../REQUISITOS.md)): functional and non-functional requirements, scope and the evolution backlog, each with its proof or marked as a target |
| **5 minutes** | The [proof matrix](PROOF-MATRIX.md), then the [overview diagram](../imagens/diagramas/system-overview.png) |
| **12 minutes** | [The 12-minute tour](https://lab.mocktstudio.com/docs/en/walkthrough/): five stops through the live demo, each claim linked to the test that proves it or to a measured number |
| **30 minutes** | [Architecture](ARCHITECTURE.md), [Ledger](LEDGER.md), [Saga of a transfer](SAGA-CHECKOUT.md), [Multi-tenancy](MULTITENANCY.md), then run `make demo-product` ([Demo](DEMO.md)) |
| **A deep dive** | [Ten-minute demo](../DEMO-EN.md), then the documents by theme below, and the tests named in each one |
| **Beginner terms** | [Glossary PT/EN](GLOSSARY.md) and the two beginner flowcharts: [a deposit step by step](../imagens/diagramas/a-deposit-step-by-step.png) and [a transfer and what happens when it fails](../imagens/diagramas/a-transfer-and-what-happens-when-it-fails.png) |

![A deposit, step by step](../imagens/diagramas/a-deposit-step-by-step.png)

## Architecture

| Document | What it covers |
|---|---|
| [Architecture](ARCHITECTURE.md) ([PT](../ARQUITETURA.md)) | The big picture: writes, reads, projections, sagas and the outbox |
| [Concepts](../CONCEITOS.md) (PT) | The ideas behind event sourcing, CQRS and sagas, in plain steps |
| [Orchestration vs choreography](ORCHESTRATION-VS-CHOREOGRAPHY.md) ([PT](../ORQUESTRACAO-VS-COREOGRAFIA.md)) | Two ways to run a saga, compared with evidence |
| [Hardening](../HARDENING.md) (PT) | Event versioning, personal-data shredding, dead letter, correlation id |
| [Event replay against approved files](EVENT-REPLAY.md) ([PT](../REPLAY-DE-EVENTOS.md)) | A recorded, anonymized corpus of 88 events and 29 journals replayed through every projector, aggregate fold and upcaster in CI, compared with golden files |
| [Event versioning with money in minor units](EVENT-VERSIONING.md) ([PT](../VERSIONAMENTO-DE-EVENTOS.md)) | Accounts money events as `long` plus currency, an upcaster that takes the currency from the stream's opening event and fails closed when an old amount has no exact conversion |
| [Fail closed](FAIL-CLOSED.md) ([PT](../FALHA-FECHADA.md)) | Every place where a bank, provider or network response is mapped, what an uncertain response does now, and how ledger sums reject a 64-bit overflow |
| [Cache stampede](CACHE-STAMPEDE.md) ([PT](../CACHE-STAMPEDE.md)) | Every cache-aside read, how concurrent misses for one key share a single load per process, and how jittered TTLs keep keys written together from expiring together |
| [Isolation levels](ISOLATION-LEVELS.md) ([PT](../NIVEIS-DE-ISOLAMENTO.md)) | Lost update, write skew, non-repeatable reads and the last ticket sold twice reproduced on Postgres, the fix for each, and how the ledger and fund holds keep their guarantees under concurrent transactions |
| [Concurrency and parallelism](CONCURRENCY-AND-PARALLELISM.md) ([PT](../CONCORRENCIA-E-PARALELISMO.md)) | I/O bound versus CPU bound in real code: the FX quote that waits on three providers together and the gate that caps how many Argon2id hashes Identity runs at once |
| [Code organization findings](../ORGANIZACAO-DO-CODIGO.md) (PT) | A read-only audit of how the repository is laid out |
| [Consistency per operation](CONSISTENCY-PER-OPERATION.md) ([PT](../CONSISTENCIA-POR-OPERACAO.md)) | What every read and write promises: strong or eventual, which store answers, how much lag is accepted and where it lands on CAP and PACELC, with each row pointing at the code |
| [Modular monolith decision](MODULAR-MONOLITH.md) ([PT](../MONOLITO-MODULAR.md)) | Why the lab is a set of distributed services, and why a small team starting the same product should begin with a modular monolith and explicit criteria for pulling a service out |
| [Money as one type](MONEY.md) ([PT](../DINHEIRO.md)) | The decision to carry money in a single `Money` type with its currency and exponent, the defects that forced it and what is still debt |
| [The saga engine versus Temporal](SAGA-VS-TEMPORAL.md) ([PT](../SAGA-VS-TEMPORAL.md)) | What the lab's own saga engine already does, what a durable workflow engine would add, and the point where switching would pay off |
| [Strangler Fig](STRANGLER-FIG.md) ([PT](../STRANGLER-FIG.md)) | Moving a slice of a legacy monolith into a new service behind the YARP gateway, from shadow mode to cutover and retirement, with the rollback switch |
| [Multi-region and disaster recovery](MULTI-REGION-AND-DR.md) ([PT](../MULTI-REGIAO-E-DR.md)) | A design for a primary and a secondary region on top of the existing Bicep: how each store would be replicated, the ledger's RPO and RTO targets and the failover runbook |

## Money and ledger

| Document | What it covers |
|---|---|
| [Ledger](LEDGER.md) ([PT](../LEDGER.md)) | The Postgres double-entry ledger, the source of truth for money, deposits and cards |
| [Tenant sharding](TENANT-SHARDING.md) ([PT](../SHARDING-POR-TENANT.md)) | A consistent hash ring with an override directory for large tenants, and an online move between shards with a short freeze and a checksum check |
| [Razao (older derived journal)](../RAZAO.md) (PT) | The earlier projection of account events, kept for reference. Not the source of truth |
| [Saga of a transfer and checkout](SAGA-CHECKOUT.md) ([PT](../SAGA-CHECKOUT.md)) | Compensation, the pivot and the six-service checkout |
| [Simulated bank](../BANCO-SIMULADO.md) (PT), [Card network](../CARTOES-REDE.md) (PT), [Providers](PROVIDERS.md) ([PT](../PROVEDORES.md)) | The ports and what simulates them |
| [Read replica and read-your-writes](READ-REPLICA.md) ([PT](../REPLICA-DE-LEITURA.md)) | Wallet balance and statement reads sent to a Postgres replica without a client losing sight of its own write, and how the lag is measured |
| [Explaining a divergence with time travel](EXPLAIN-DIVERGENCE.md) ([PT](../EXPLICAR-DIVERGENCIA.md)) | The `explain_divergence` agent tool: how it rebuilds the state of a past moment from events to say why the ledger and the bank disagree, and the guardrails around it |
| [Transfer receipt codes](RECEIPT-CODES.md) ([PT](../CODIGO-DE-COMPROVANTE.md)) | A short public code per transfer that a customer can read out loud, that reveals no volume and that is useless for guessing another receipt |

## Messaging

| Document | What it covers |
|---|---|
| [Dual write and outbox](DUAL-WRITE.md) ([PT](../DUAL-WRITE.md)) | Why two writes are dangerous and how the outbox fixes it |
| [Leader election](LEADER-ELECTION.md) ([PT](../ELEICAO-DE-LIDER.md)) | How replicas pick one projection leader through a Postgres lease, and how a fencing token keeps a paused former leader from moving a checkpoint |
| [Messaging](../MENSAGERIA.md) (PT), [Kafka lag](../LAG-KAFKA.md) (PT) | Brokers, inbox, dead letter, consumer lag |

## Security and auth

| Document | What it covers |
|---|---|
| [Auth and security summary](AUTH-AND-SECURITY.md) | English map and summary of the four documents below |
| [Authentication](../AUTENTICACAO.md), [Identity security](../SEGURANCA-IDENTIDADE.md) (includes sign-up and e-mail confirmation), [BFF](../BFF.md), [Web security](../SEGURANCA-WEB.md) (PT) | Tokens, sessions, cookie-only browser, CSRF, refresh, what is not proven |
| [Multi-tenancy](MULTITENANCY.md) ([PT](../MULTITENANCY.md)) | Tenant from the token, roles, Keycloak, the limits |
| [PCI scope](PCI-SCOPE.md) ([PT](../ESCOPO-PCI.md)) | Why no card number, security code or track data gets in, and the tests that scan the card flow for it |
| [Agents](../AGENTES.md) (PT), [Review rules](../REVIEW-RULES.md) (PT), [AGENTS.md](../../AGENTS.md) (PT) | Agent tooling, MCP, audit, rules for AI-written code |
| [ES256 tokens, JWKS and key rotation](JWT-KEY-ROTATION.md) ([PT](../ROTACAO-DE-CHAVES-JWT.md)) | ES256 signing in Identity, validation against a published JWKS, and swapping the signing key without dropping a live session |
| [Password reset and pending account cleanup](PASSWORD-RESET.md) ([PT](../RECUPERACAO-DE-SENHA.md)) | Getting back in without revealing which e-mails are registered, signing out every session on a password change, and removing accounts that were never confirmed |

## Realtime and read path

| Document | What it covers |
|---|---|
| [Realtime](REALTIME.md) ([PT](../TEMPO-REAL.md)) | Server-Sent Events streams, resume, fallback, limits |
| [Hot read cache](../CACHE-QUENTE.md) (PT) | Redis and in-memory cache, consistency rule |
| [Statement export](STATEMENT-EXPORT.md) ([PT](../EXPORTACAO-EXTRATO.md)) | Asynchronous CSV export to MinIO, durable jobs, pre-signed URLs, retention |
| [Resumable KYC upload](KYC-UPLOAD.md) ([PT](../UPLOAD-KYC.md)) | Pre-signed multipart upload straight to MinIO, resume by listing parts, per-customer quota, fail-closed scan state machine |
| [Hot accounts](HOT-ACCOUNT.md) ([PT](../CONTA-QUENTE.md)) | Sub-balance shards for an account under a burst of credits, sweep, conservation checks, before and after numbers |
| [SSE load](SSE-LOAD.md) ([PT](../CARGA-SSE.md)) | The load test for account streams: open streams, delivery latency and what one run on a single machine showed |
| [Statement search](STATEMENT-SEARCH.md) ([PT](../BUSCA-NO-EXTRATO.md)) | Text search and merchant suggestions over the statement, why search lives in Postgres while the statement stays in Mongo, and when a dedicated engine would pay off |
| [Money in and out chart](CASHFLOW.md) ([PT](../ENTRADAS-E-SAIDAS.md)) | How the console builds the account's money in and out chart and how the card reconciles with the ledger |
| [Tenant analytics](TENANT-ANALYTICS.md) ([PT](../ANALYTICS-DO-TENANT.md)) | Weekly operations and totals per movement type for a partner bank's admin, served from a dedicated read model, with its lag and rebuild cost |

## Operations and delivery

| Document | What it covers |
|---|---|
| [Delivery](../ENTREGA.md), [Deploy of the public lab](../DEPLOY.md), [Operations](../OPERACOES.md) (PT) | Images, k3s, the public VPS, runbooks |
| [Scaling consumers on Kafka lag](KEDA-SCALING.md) ([PT](../ESCALA-KEDA.md)) | KEDA on the local k3s, replica ceiling at the partition count, a live run going from 1 to 6 replicas and back, offline validation in CI |
| [SLOs](../SLO.md), [Observability](../OBSERVABILIDADE.md) (PT), [Alerting and logs](ALERTING-AND-LOGS.md) ([PT](../ALERTAS-E-LOGS.md)) | Burn-rate alerts, traces, metrics, Alertmanager routing, Loki logs by correlation id |
| [Load test](../CARGA.md), [Limits and degradation](../LIMITES-E-DEGRADACAO.md) (PT) | One local run with caveats, 429 and 503 contract |
| [Roadmap](../ROADMAP.md) (history), [Product roadmap](../ROADMAP-PRODUTO.md) (PT) | Phases 0 to 11 and 12 to 22 |
| [CI pipeline](CI-PIPELINE.md) ([PT](../PIPELINE-DE-CI.md)) | What each CI job does, how every image is built once per commit and promoted by digest, and which parts have run and which are only written |
| [L7 gateway](GATEWAY.md) ([PT](../GATEWAY.md)) | Two Accounts replicas behind YARP: spreading requests, taking a sick replica out of rotation, retrying only what is safe and shutting down without cutting a request or a stream |
| [A rate limit shared across replicas](DISTRIBUTED-RATE-LIMIT.md) ([PT](../LIMITE-DE-TAXA-DISTRIBUIDO.md)) | The per-caller limit shared through Redis with GCRA, and what each route does when Redis goes down |
| [Transfer waiting room](WAITING-ROOM.md) ([PT](../SALA-DE-ESPERA.md)) | A line that is fair across tenants for transfers that arrive when the service is at its limit, instead of a bare 503 |

## Product and demo

| Document | What it covers |
|---|---|
| [Demo](DEMO.md), [Ten-minute demo](../DEMO-EN.md) ([PT](../DEMO.md)) | Scripts, failure drills, the public lab |
| [Error codes](ERROR-CODES.md) ([PT](../CODIGOS-DE-ERRO.md)) | Every stable error code the services answer, generated from the source and checked in CI |
| [Front contract](../FRONT-CONTRACT.md), [Front design](../FRONT-DESIGN.md), [Design](../DESIGN.md), [Design references](../DESIGN-REFERENCES.md) (PT) | OpenAPI, typed client, screens |
| [Visual documentation](../DOCUMENTACAO-VISUAL.md) (PT) | The diagrams in two languages and how to regenerate them |

## Glossary

| Document | What it covers |
|---|---|
| [Glossary PT/EN](GLOSSARY.md) | Every term, with a plain explanation in both languages |

Sign-up with e-mail confirmation is covered in [Identity security](../SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail) and [AUTH-AND-SECURITY](AUTH-AND-SECURITY.md), and the realtime streams in [Realtime](REALTIME.md). Their diagrams are [e-mail confirmation](../imagens/diagramas/email-confirmation.png), [Server-Sent Events](../imagens/diagramas/realtime-sse.png) and [deployment](../imagens/diagramas/deployment.png).

Every diagram exists in English and in Portuguese (`.pt.png`), and [Visual documentation](../DOCUMENTACAO-VISUAL.md) lists them all and says how to regenerate them.
