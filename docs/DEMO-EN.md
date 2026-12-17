# Ten-minute demo

> There is now a single reference script: [the 12-minute tour](../docs-public/content/en/walkthrough.md), five stops through the live demo where every claim names the test that proves it or a measured number, and a CI check (`docs-public/tests/walkthrough.test.mjs`) fails when a quoted test disappears. This older script, centered on the money lifecycle, stays here as study material.

This script walks you through the money lifecycle in ten minutes, from funding a wallet to an agent reading the books, with what to show and what to say at each step. Every command below was run against the stack in this repository, and the output shown is from `make demo-product`.

## Before you start

```bash
cp .env.example .env
make key                 # paste the value into PRIVACY_MASTER_KEY in .env
openssl rand -base64 48  # paste into AUTH_SIGNING_KEY in .env
openssl rand -base64 48  # paste into BFF_SESSION_KEY in .env (the BFF refuses to start without it)
make key                 # paste into PASSWORD_PEPPER in .env (Identity refuses to start without it)
make up-agents           # EventStoreDB, Postgres, FakeBank, Ledger and AgentTools
make demo-product        # the money lifecycle in about 2 seconds
```

Keep the Jaeger UI open at http://localhost:16687 (`make up-tracing`) and the console at http://localhost:5173 (`make web`, always through `localhost`).

## Script

| Time | Topic | Show | Say |
|---|---|---|---|
| 0:00 | Framing | The diagram in the README | "There's an event sourced core, a double-entry ledger as the source of truth for money, and everything external sits behind a port I can simulate now and swap later." |
| 1:30 | Money lifecycle | `make demo-product`, steps 1 to 3 | "We fund a wallet, open a term deposit with the merchant reward paid upfront, then authorize, capture and settle a card payment. Each step is a command against an aggregate and a balanced journal entry." |
| 3:30 | The books balance | Step 5, `balanced True, sumMinor 0` | "A trial balance that doesn't sum to zero is a bug, so both a test and an alert watch it." |
| 4:30 | Reconciliation | Step 4, then `docs/BANCO-SIMULADO.md` | "We compare the bank statement with our books. Anything that doesn't match opens an ops item with an owner and an SLA, instead of being fixed silently." |
| 6:00 | Failure on purpose | `docs/SLO.md`, the live proof section | "I stopped FakeBank under steady traffic. 40% of reconciliations returned 503, and the fast-burn page alert reached the alert sink about two minutes later. It resolved after I restarted the bank." |
| 7:30 | Agents | Step 6 | "The agent gets a token with one scope, the tenant comes from the token, and every call lands in a hash-chained audit log. A statement call without the scope is refused, and it's still audited." |
| 9:00 | Close | The [proof matrix](en/PROOF-MATRIX.md) | "Here's what I proved, what I simulated, and what I can't prove without the real provider." |

## Break it on purpose

1. Show concurrency with `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals hit an account holding 100, and exactly three succeed.
2. Show replay by deleting the read model and rebuilding it from the event store: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.
3. Show duplicate and stale deliveries with `The_same_event_applied_twice_changes_nothing`, and with `A_replayed_webhook_is_refused_once_its_timestamp_is_too_old` for the webhook signature window.
4. Kill the orchestrator mid-saga. After a restart, the transfer finishes without debiting twice.

## If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| `AUTH_SIGNING_KEY is not set` | `.env` is missing the key | Generate one and rerun |
| 401 from the Ledger | The key differs between `.env` and the running containers | Recreate the containers after changing it |
| Step 6 fails | AgentTools isn't up | `make up-agents` |
| The screen says the service is unreachable | It was opened through `127.0.0.1` | Use `http://localhost:5173` |
| The console signs out right after sign in, or every call is 403 `csrf.rejected` | The page was opened from an origin that isn't in `Bff:AllowedOrigins` (`FRONT_ORIGIN`) | Use `http://localhost:5173`, or set `FRONT_ORIGIN` and recreate the BFF |
| A `BFF_SESSION_KEY` error when the stack starts | The key is missing from `.env` | Generate one and run `make up-bff` |

## What this demo does not prove

- It doesn't prove anything about real banks, real card networks or real KYC providers, because everything external is simulated.
- It doesn't prove latency or throughput, since this script measures nothing. One local load run exists in [CARGA.md](CARGA.md), with its own caveats (one machine, one node, not a capacity claim).
- It doesn't prove a real Azure deployment. `deploy/azure/main.bicep` compiles and passes the linter in CI, but it was never deployed.
- It doesn't prove anything about several nodes, because every piece runs as a single instance.
