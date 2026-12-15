# Strangler Fig: moving routes out of a monolith behind the YARP gateway

This page shows you how the lab migrates a slice of a legacy monolith into a new service without stopping traffic and without changing the contract clients already depend on. You'll see how DDD bounded contexts pick the seam, how the anti-corruption layer keeps the new model clean, how the gateway walks each route from shadow mode to full cutover and retirement, how the rollback switch works, and what the tests do and don't prove at each step.

Portuguese version: [../STRANGLER-FIG.md](../STRANGLER-FIG.md).

## The design

```mermaid
flowchart LR
    C[Client] --> G[YARP gateway<br/>StranglerFacade]
    G -->|X-Strangler-Target: legacy| L[Legacy monolith<br/>Lab.LegacyMonolith]
    G -->|X-Strangler-Target: modern| M[Movements service<br/>Lab.Movements]
    G -.->|read-only shadow copy| L
    G -.->|read-only shadow copy| M
    M -->|ACL: export and translate| L
    M -->|ACL: write back while WriteBack=true| L
```

There are three processes. The monolith (`src/Services/LegacyMonolith/Lab.LegacyMonolith`) keeps accounts, movements and transfers in three shared tables and serves the published routes `GET /accounts/{id}/statement`, `GET /accounts/{id}/transfers` and `POST /transfers`. The new service (`src/Services/Movements/Lab.Movements`) has its own model in long minor units, translates the legacy data at its edge and serves the exact same routes with the exact same contract. The gateway (`src/Services/Gateway/Lab.Gateway`) decides, request by request, which of the two answers.

The published contract stays frozen for the whole migration, and that's what makes the switch invisible to clients. The monolith has always sent amounts as text with two decimals and a point (`"1374.55"`) and timestamps in Brasilia time (`"2026-12-15T10:30:00-03:00"`), so the new service renders the same thing from its internal model, which never uses text or floating point for money.

## Picking the seam: one bounded context at a time

The question that picks the seam is who owns which data, not which routes look small. In the monolith, the statement, the transfer history and the transfer itself all read and write the same movement rows: a transfer writes a debit and a credit, the statement sums those movements, and the history lists the transfers that produced them. All three belong to the same bounded context, which the lab calls Movements, and the same invariant (the balance never goes negative) runs through all of them.

That's why the unit of migration in the gateway is the seam (`Seam`), not the route. A seam groups every route of one context, and they all move together at the same stage. If the transfer moved to the new service while the statement stayed on the monolith, a client would make a transfer and not see it on the statement, or would see a balance that doesn't match what was debited. Moving by context rules that out, and plan validation guarantees that a route belongs to exactly one seam.

In practice, three signals help you find the outline of a context inside a monolith:

- The tables a set of routes writes. If two routes write the same table, they migrate together, or one of them starts writing through the owner.
- The invariant that has to live in a single transaction. A balance that can't go negative ties the transfer to the statement.
- The language. The monolith speaks `CD_EMPRESA`, `NR_CONTA` and `TP_MOV`, while the new context speaks tenant, account and signed movement. Wherever the language changes, the translation lives in one layer, and that layer is the boundary.

Different contexts migrate independently. The plan unit tests (`StranglerPlanTests`) show two seams, `movements` in canary and `customers` already retired, each matching only its own routes. The lab implements only the Movements seam end to end.

## The anti-corruption layer

The anti-corruption layer lives in `Lab.Movements/LegacyAcl` and is the only code in the new service that knows about the legacy system. It keeps its own copy of the monolith's wire format (`LegacyWire.cs`) on purpose, instead of referencing the legacy project, so a change on the monolith breaks this layer and nothing behind it. The architecture test `The_movements_domain_never_sees_the_legacy_model_and_the_new_service_never_links_the_monolith` locks in that the `Lab.Movements.Domain` namespace depends on neither this layer, ASP.NET nor HTTP, and that the two codebases never reference each other.

| Legacy | New model | Translation rule |
|---|---|---|
| `VL_MOV` `"1234,56"` with `TP_MOV` `C` or `D` | `AmountMinor` `123456` or `-123456` | Exactly two digits after the comma, no sign in the text, no `long` overflow; an unknown type is refused |
| `DT_MOV` `"15/12/2026 10:30:00"` | `DateTimeOffset` in UTC | Brasilia wall-clock time at a fixed UTC-3, since Brazil dropped daylight saving in 2019 |
| `NR_CONTA` `"0000000042"` | `AccountId` `"42"` | Exactly ten digits; on the way back, the id is padded with zeros |

The account id a client sends goes through the same rule. The monolith pads whatever it gets with zeros, so `42`, `042` and `0000000042` are one account there, and the new service reads the id the same way (`PublicContract.CanonicalAccountId`) on the statement, the history and the transfer. Without that, a client sending `0042` would get a statement from the monolith and a 404 from the new service, and repeating an `Idempotency-Key` with the id spelled differently would turn into a 409 on one side only.
| `CD_EMPRESA` | `TenantId` | A row without a tenant is refused |

The layer refuses a row it can't read instead of guessing. The import translates everything before it writes anything, so one bad row makes the whole import answer 422 `import_rejected` and nothing lands half done. The import also checks that every exported row belongs to the requested tenant and writes by upsert on the legacy keys, which means running the same import twice changes nothing.

The translation runs the other way too. While `Legacy:WriteBack` is on, the new service validates the transfer, translates the request into the native format (`VL` `"12,05"`, ten-digit accounts) and only accepts it after the monolith has recorded it through the native `POST /legacy/transferir` route. The monolith's answer, carrying the transfer id, the sequence numbers and the timestamp, is translated and stored in the new model, so the ids a client sees are the same on both sides.

## The five stages

Each seam's stage is configuration (`Strangler:Seams:{name}:Stage`) and changes on a reload, with no deploy.

| Stage | Who answers | Shadow copy | Writes |
|---|---|---|---|
| `Legacy` | Monolith | None | Monolith |
| `Shadow` | Monolith | Reads copied to the new service | Monolith, never mirrored |
| `Canary` | New service for canary tenants, monolith for everyone else | Reads copied to the other side | Whichever side answers the tenant; on the new service, written back to the monolith |
| `Cutover` | New service | Reads copied to the monolith (reverse shadow) | New service, written back to the monolith |
| `Retired` | New service | None | New service only, with `Legacy:WriteBack=false` |

The facade (`StranglerFacade`) runs before routing. It deletes any `X-Strangler-Target` the client sent, matches the method and path against the seams, picks the side and writes the internal header. The YARP routes `strangler-legacy` and `strangler-modern` match on that header, ahead of the default route, and strip it before forwarding. A client therefore never picks the side, and `A_client_cannot_pick_the_side_with_the_internal_header` proves it in both directions. Routes outside every seam go to the usual cluster at no cost beyond the path check.

## Shadow traffic and parity

In shadow mode the client gets the primary side's answer, and the gateway sends a copy of the same read to the other side at the same time. The copy leaves together with the primary request, so both sides read the same moment, and the comparison runs after the client already has its response, off the request path. A slow or broken shadow shows up only in the metric and the log, never in the client's latency or errors. The copy carries `X-Strangler-Shadow: true`, and a client can't forge that header because the facade strips it on the way in as well.

Only `GET` and `HEAD` are shadowed, and a `HEAD` follows the `GET` route of its seam so it doesn't fall through to the usual cluster. Mirroring a `POST /transfers` would move money twice, so writes are never copied, and `Shadow_mode_never_mirrors_a_write_and_catches_the_new_service_falling_behind` checks that a transfer made in shadow mode doesn't exist on the new service.

`ParityComparer` compares the status and the body. For JSON, property order doesn't matter, array order does, numbers compare by value, and fields listed in `IgnoreFields` are skipped at any depth. The report lists the paths that differ, such as `$.balance` or `$.entries[2].amount`, up to ten of them, and never the values, so the mismatch log doesn't leak a balance. Responses larger than `MaxCompareBytes` (256 KiB) aren't compared and count as `skipped`.

The metrics go out on the `Lab` meter, which the gateway now registers with OpenTelemetry:

| Metric | Tags | Meaning |
|---|---|---|
| `lab.strangler.routed` | `seam`, `stage`, `target` | Requests on a strangled route and the side that answered; during a rollback, `stage` is `rollback` |
| `lab.strangler.parity` | `seam`, `route`, `primary`, `outcome` | Shadow comparisons, with `outcome` set to `match`, `mismatch`, `error` or `skipped` |
| `lab.strangler.config_rejected` | none | Configuration reloads refused by validation |

The most common divergence in a real migration is the new service falling behind, and shadow mode exists to surface it. In the test, a transfer made on the monolith in shadow mode leaves the new service stale, and the next read counts a `mismatch` while the client still gets the correct balance from the monolith. A fresh import brings the new service back in line, and the following read counts a `match`. The working rule that follows is to move from `Shadow` to `Canary` only once the seam's `mismatch` rate has stayed at zero for a window you choose.

## Tenant canary

The canary picks by tenant rather than by request, because a tenant with writes on one side and reads on the other would see data that doesn't add up. A tenant joins the canary if it's listed in `CanaryTenants` or if its bucket is below `CanaryPercent`. The bucket is the FNV-1a hash of the tenant id modulo 100, identical in every process and on every gateway replica, and raising the percentage never sends a tenant that already migrated back to the monolith. The unit tests prove the bucket is stable, pinning the values for `acme` and `globex`, and that across 2,000 synthetic tenants the migrated share stays within 4 points of the requested percentage and only grows. A request without a tenant stays on the monolith.

The tenant comes from the header set in `Strangler:TenantHeader` (`X-Tenant-Id` by default). In the canary test, `acme` reads and writes on the new service while `globex` stays on the monolith, `acme`'s transfer shows up in the monolith's history with the same id thanks to the write-back, repeating the same `Idempotency-Key` returns the same response, and the three shadowed reads, two of them reverse shadows, finish without a single mismatch.

## Rollback without a restart

The rollback switch is `Strangler:Seams:{name}:Rollback`. When it's on, everything in the seam goes to the monolith and the gateway stops sending shadow traffic to the new service, since the reason for a rollback is usually that the new service is in trouble. The switch takes effect on a configuration reload: `StranglerPlans` listens to `IOptionsMonitor`, compiles and validates the new plan and swaps it in atomically, without restarting the gateway.

Rolling back loses no write because, until retirement, every transfer the new service accepts was recorded on the monolith first. `The_rollback_switch_sends_everything_back_without_a_restart_and_loses_no_write` makes a transfer in `Cutover`, turns rollback on, reads the history from the monolith and finds the transfer under the same id, checks that no shadow comparison happened during the rollback, and then rolls forward to the new service again.

An invalid reload never takes a seam down. If the new configuration fails validation, the gateway logs the error, adds to `lab.strangler.config_rejected` and keeps the previous plan. At startup, an invalid plan keeps the gateway from starting, which `An_invalid_plan_stops_the_gateway_from_starting` proves.

## Full cutover and retirement

In `Cutover` the new service answers everything, and reads are still copied to the monolith as a reverse shadow. Because the write-back keeps the monolith complete, that shadow keeps measuring parity after the cutover, and it's what gives you the confidence to retire.

Retiring is a deliberate step in three parts: put the seam in `Retired`, run the new service with `Legacy:WriteBack=false`, and only then switch off the monolith's routes. In `Retired` the gateway never sends anything to the monolith, not even shadow traffic, and it refuses the rollback switch because there's nowhere left to go back to. For the same reason, a reload that moves the seam out of `Retired`, drops it from the plan or releases one of its routes is refused like an invalid plan: the monolith stopped receiving writes when write-back was turned off, so sending the seam back there would serve stale data. At startup there's no previous plan, which means undoing a retirement on purpose takes a gateway restart with the new configuration, and that stays an explicit decision for whoever runs it. `A_retired_seam_never_reaches_the_monolith_and_refuses_the_rollback_switch` stops the monolith process, makes a transfer that the new service validates and records on its own, tries to turn rollback on and sees the reload refused, tries to move the seam back to `Cutover` and sees that reload refused too, and keeps getting served by the new service. Transfer ids and sequence numbers continue the ranges the import brought in, so an id a client has already seen is never reused. That assumes every tenant was imported before retirement.

Before retirement, the new service fails closed on writes. If the monolith doesn't answer, `POST /transfers` returns 503 `legacy_unavailable` and nothing is written to the new model, as `A_write_on_the_new_service_fails_closed_while_the_monolith_cannot_record_it` proves. The client retries with the same `Idempotency-Key`, and the monolith, which also deduplicates on the key, doesn't repeat the effect.

## Running it

The gateway's sample configuration lives in `src/Services/Gateway/Lab.Gateway/appsettings.Strangler.json`, with the `movements` seam in `Shadow`, the monolith on `localhost:5098` and the new service on `localhost:5099`. The `Strangler` environment loads that file:

```bash
Legacy__SeedDemo=true dotnet run --project src/Services/LegacyMonolith/Lab.LegacyMonolith --urls http://localhost:5098
Legacy__BaseAddress=http://localhost:5098 dotnet run --project src/Services/Movements/Lab.Movements --urls http://localhost:5099
ASPNETCORE_ENVIRONMENT=Strangler dotnet run --project src/Services/Gateway/Lab.Gateway --urls http://localhost:5095

curl -X POST -H 'X-Migration-Key: dev-migration-key' http://localhost:5099/migration/tenants/acme/import
curl -H 'X-Tenant-Id: acme' http://localhost:5095/accounts/42/statement
```

The `dev-legacy-key` and `dev-migration-key` values are development defaults, and any other environment should set `Legacy:ApiKey` and `Migration:ApiKey`. None of these services is in Compose or in the deployment.

## How it's proven

- `tests/Unit/Lab.Gateway.Tests`: the decision per stage, rollback, the canary by list and by percentage, bucket stability, plan validation (rollback on a retired seam, a stage outside the five, a percentage outside 0 to 100, a route in two seams, a malformed route), refusing a reload that moves, drops or shrinks a retired seam, a `HEAD` following the `GET` route, two independent seams, parity comparison and the bounded response copy.
- `tests/Unit/Lab.Movements.Tests`: translation of amounts, timestamps, accounts, types and tenant, the refusals of the anti-corruption layer, rendering of the published contract, reading a zero-padded account id, and the new service's store (idempotent upsert, tenant scoping, a local transfer that sums to zero, idempotency and the overdraft refusal).
- `tests/Integration/Lab.Strangler.IntegrationTests`: the three real processes on free ports. `Parity_holds_between_the_monolith_and_the_new_service_after_the_acl_import` is the parity test: after the import, the statement and history for nine tenant and account pairs, including a missing account, another tenant's account and ids written with leading zeros, come out identical from both services, and a transfer sent with a zero-padded id, repeated with the same key, gets the same answer from the new service and from the monolith. The rest cover shadow reads, unmirrored writes and lag, the internal header, the canary, rollback, retirement, failing closed, an invalid plan and the `Strangler` environment shipped in the repository.
- `tests/Architecture`: the gateway knows neither the monolith's code nor the new service's, and the Movements domain never sees the legacy model.

## What is not proven yet

- Both services keep everything in memory. Nothing survives a restart, and there's no test against a real database or with concurrent replicas of the new service.
- The demo services have no authentication. The tenant arrives in the `X-Tenant-Id` header, which the gateway and the services trust. Everywhere else in the lab the tenant comes from a validated token, and bringing the canary into that world would require the gateway to read the tenant from a token, which hasn't been done.
- Syncing from the legacy system to the new service is a hand-triggered import, not continuous change data capture. Between two imports, shadow mode reports the divergence, as the test shows, but there's no automatic sync.
- The write-back is synchronous, so until retirement a write on the new service depends on the monolith being up. A crash between the monolith recording a transfer and the new service recording it locally hasn't been tested. The design relies on a retry with the same key, which the monolith deduplicates, but no test kills the process at that point.
- Shadow mode only compares reads. The write rules on each side (amount format, insufficient funds, a reused key) are compared only by each side's unit tests, not by a differential test that sends the same request to both.
- Shadow traffic doubles the read load on the other side and has no sampling. There was no load test, and background comparisons aren't drained when the gateway shuts down.
- The percentage canary is proven only in unit tests. The integration test uses the tenant list.
- Only one gateway was tested. How a reload reaches several gateway replicas depends on how configuration gets to each of them and wasn't tested, although the canary bucket is the same on all of them.
- The metrics were checked with a `MeterListener` inside the test process. Exporting them to a collector, a dashboard and a mismatch alert weren't built.
- The commands under Running it weren't exercised by a test. The `Strangler` environment test starts the gateway with the shipped file, but with the other two services on free ports.
- Choosing the seam by bounded context is a design argument. The code only guarantees that a route belongs to one seam and that the new domain never sees the legacy model.
