# Ten-minute demo

Every command below was run against the stack in this repository. The output shown is from `make demo-product`.

## Before you start

```bash
cp .env.example .env
make key                 # paste the value into PRIVACY_MASTER_KEY in .env
openssl rand -base64 48  # paste into AUTH_SIGNING_KEY in .env
openssl rand -base64 48  # paste into BFF_SESSION_KEY in .env (the BFF refuses to start without it)
make up-agents           # EventStoreDB, Postgres, FakeBank, Ledger and AgentTools
make demo-product        # the money lifecycle in about 2 seconds
```

Keep open: the Jaeger UI at http://localhost:16687 (`make up-tracing`) and the console at http://localhost:5173 (`make web`, always through `localhost`).

## Script

| Time | Topic | Show | Say |
|---|---|---|---|
| 0:00 | Framing | The diagram in the README | "Event sourced core, a double-entry ledger as the source of truth for money, and everything external behind a port I can simulate and later swap." |
| 1:30 | Money lifecycle | `make demo-product`, steps 1 to 3 | "Fund, term deposit with the merchant reward paid upfront, card authorize, capture, settle. Each step is a command against an aggregate and a balanced journal entry." |
| 3:30 | The books balance | Step 5, `balanced True, sumMinor 0` | "A trial balance that does not sum to zero is a bug, so a test and an alert both watch it." |
| 4:30 | Reconciliation | Step 4, then `docs/BANCO-SIMULADO.md` | "The bank statement is compared with our books. Anything that does not match opens an ops item with an owner and an SLA instead of being fixed silently." |
| 6:00 | Failure on purpose | `docs/SLO.md`, the live proof section | "I stopped FakeBank under steady traffic. 40% of reconciliations returned 503 and the fast-burn page alert reached the alert sink about two minutes later. It resolved after I restarted the bank." |
| 7:30 | Agents | Step 6 | "The agent gets a token with one scope, the tenant comes from the token, and every call lands in a hash-chained audit log. A statement call without the scope is refused and still audited." |
| 9:00 | Close | The proof matrix in the README | "What I proved, what I simulated, and what I cannot prove without the real provider." |

## Break it on purpose

1. **Concurrency.** `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals on an account holding 100, exactly three succeed.
2. **Replay.** Delete the read model and rebuild it from the event store: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.
3. **Duplicate and stale deliveries.** `The_same_event_applied_twice_changes_nothing`, and `A_replayed_webhook_is_refused_once_its_timestamp_is_too_old` for the webhook signature window.
4. **Kill the orchestrator mid-saga.** The transfer finishes after a restart without debiting twice.

## If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| `AUTH_SIGNING_KEY is not set` | `.env` missing the key | Generate one and rerun |
| 401 from the Ledger | Key differs between `.env` and the running containers | Recreate the containers after changing it |
| Step 6 fails | AgentTools is not up | `make up-agents` |
| Screen says the service is unreachable | Opened through `127.0.0.1` | Use `http://localhost:5173` |
| Console signs out right after sign in, or every call is 403 `csrf.rejected` | The page was opened from an origin that is not in `Bff:AllowedOrigins` (`FRONT_ORIGIN`) | Use `http://localhost:5173` or set `FRONT_ORIGIN` and recreate the BFF |
| `BFF_SESSION_KEY` error when the stack starts | The key is missing from `.env` | Generate one and run `make up-bff` |

## What this demo does not prove

- Real banks, real card networks and real KYC providers. Everything external is simulated.
- Latency and throughput. This script measures nothing. One local load run exists in [CARGA.md](CARGA.md), with its own caveats (one machine, one node, not a capacity claim).
- A real Azure deployment. `deploy/azure/main.bicep` compiles and passes the linter in CI, but it was never deployed.
- Several nodes. Every piece runs as a single instance.
