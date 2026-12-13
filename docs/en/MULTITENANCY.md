# Multi-tenancy and Keycloak

Portuguese original: [../MULTITENANCY.md](../MULTITENANCY.md)

> **In plain words**
>
> - A tenant is one customer organization of the platform, here a partner bank. Each tenant has its own currency, time zone and language.
> - The tenant is carried from the login token all the way down to the stored data, so one bank can never see another bank's data.
> - If you ask for something that belongs to another tenant, you get the same "not found" answer as for something that does not exist, so you cannot even confirm it is there.
> - Login can come from Keycloak (a standard identity server) or from the lab's own token issuer. The document ends with what is not proven.

Each partner bank is a tenant. The tenant travels from the token to the projection, and crossing the boundary never reveals that the data exists.

## What a tenant is here

| Tenant | Currency | Time zone | Language |
|---|---|---|---|
| `default` | BRL | America/Sao_Paulo | pt-BR |
| `uk` | GBP | Europe/London | en-GB |
| `us` | USD | America/New_York | en-US |
| `br` | BRL | America/Sao_Paulo | pt-BR |

The configuration is hierarchical: platform, then tenant, then product (`TenantCatalog`, project `Lab.Tenancy`). Currency, time zone, language, per-operation limit and the KYC requirement come from there.

The catalog also says whether the tenant is on and which currencies it books in:

- `Disabled: true` switches the tenant off. Its data stays, but every service that honors the catalog refuses it.
- `AllowedCurrencies` is the list of currencies the tenant may book in. Without a list there is no currency restriction. In the demo, `uk` books only in GBP, `us` only in USD and `br` only in BRL; `default` has no list.
- `TenantCatalog.Admit(tenant, currency)` is the single gate and it fails closed: an unknown tenant gets 403 `tenant.unknown`, a disabled one 403 `tenant.disabled`, a currency outside the list 422 `tenant.currency_not_allowed`. Always as `application/problem+json`, with the code in `title`.

Why a new field instead of reusing `Currency`: `Currency` is the bank's home currency, used for display and for opening accounts. The list is the licence to book. Keeping them apart lets a bank with wallets in more than one currency be configured without changing what `Currency` means, and a tenant without a list behaves as before.

## Where the tenant passes through

1. **Token:** the `tenant` claim. Keycloak issues it from a user attribute, and the internal issuer writes it into the JWT.
2. **Command and event:** `AccountOpened` carries `TenantId`. Old events without the field are still readable (tolerant reader), so there was no version bump.
3. **Read model:** `AccountView.TenantId`, filtered on every query.
4. **Calls between services:** the `ServiceTokenHandler` uses the tenant from the context (`TenantContext`, AsyncLocal), so a saga step of tenant `uk` cannot reach an account of `us`.

## Access rules

- An account of another tenant returns a **404 identical to the one for a nonexistent account**, with the same code `aggregate.not_found`. Guessing an id confirms nothing.
- Inside the tenant, a customer only acts on their own account (403 `account.forbidden`). Operator and administrator see the whole tenant. The platform service has no tenant claim.
- The account currency must be the tenant's currency (422 `account.currency_not_allowed`).
- `GET /tenants/{id}/settings` is for staff only (401 without a token, 403 for a customer). An operator reads only its own tenant: another tenant answers 404 `tenant.not_found`, the same as a tenant that does not exist. A platform admin, with no tenant claim, reads any.

## Ledger and catalog

`Lab.Ledger` admits the tenant in two layers:

1. **Every ledger route** (wallet, statement, term deposit, card, payout, operations and trial balance) goes through a filter that admits the token's tenant before it runs. A token of an unknown or disabled tenant gets 403, on reads and on writes.
2. **Every command that opens a money movement** (`FundWalletCommand`, `OpenDepositCommand`, `AuthorizeCardCommand`, `RequestPayoutCommand`) calls `Admit(tenant, currency)` before any journal. This also covers the authorization that arrives from the card network, which does not go through HTTP.

A resource read by id (deposit, card, payout) still answers 404 `aggregate.not_found` to another tenant. When the reader is a platform service, the resource's own tenant is admitted too, so a resource of a disabled tenant answers 403.

## Cells: the whale tenant's ledger in another database

Application isolation does not solve the noisy neighbor: if every tenant writes to the same Postgres, a large tenant that locks a table or fills the pool slows everyone down. The answer here is to put the ledger in **cells**. A cell is a journal store of its own (a Postgres database, or a schema), with its own connection pool and its own write bulkhead. Each tenant lives in one cell.

- **Placement map in the catalog.** `Tenants:{id}:Settings:Cell` says where the tenant starts; without the field it stays in the `shared` cell. Cells come from `Ledger:Cells:{name}:ConnectionString`, with optional `Schema` and `MaxConcurrentWrites` (default 64). Without `Ledger:Cells`, the ledger runs one store, as before.
- **Fails closed at startup.** A tenant in a cell that does not exist, a cell without a connection string, an invalid name, two cells pointing at the same database and schema, cells without the control database (`Postgres:ConnectionString`), or a recorded placement pointing at a removed cell: the service does not start, and the message names the tenant and the cell.
- **The domain does not know.** Handlers still talk to `IJournalStore`. `CellRoutedJournalStore` finds the tenant (in the journal, the account name or the argument), resolves the cell and talks only to that cell's store. No read path joins two cells.
- **Bulkhead per cell.** The process write capacity (`Capacity:WriteConcurrency`) is one for every tenant. Without the cell bulkhead, writes stuck on a locked cell would take every slot and the neighbor would get 503 `service_saturated`; the test shows it happening. With it, the locked cell holds at most `MaxConcurrentWrites` slots, and its next writes get 503 `ledger.cell_saturated` at once, with `Retry-After`.
- **Recorded placement.** A migration writes the new cell to the placement directory (`ledger_placements`, in the control database, with an insert-only history). The answer is cached for `Ledger:Placement:CacheSeconds` (default 2). A stale cache cannot put money in the wrong place: the old cell keeps a fence that refuses the tenant, and the router asks again.

### Migration between cells

`dotnet Lab.Ledger.Api.dll cells move TENANT CELL` runs with the same configuration as the service (also `cells list`, `cells checksum TENANT` and `cells abort TENANT`):

1. Marks the tenant `migrating` in the directory. Every write of the tenant now gets 503 `ledger.tenant_migrating` with `Retry-After: 2`; reads keep going to the source cell.
2. Freezes the tenant in both cells. The fence is a row in `ledger_tenant_fences` written under an exclusive advisory lock of the tenant; every write takes the same lock in shared mode and reads the fence in its own transaction. So the freeze waits for writes in flight to finish, and no new write gets in after it, not even one from a replica with a stale cache.
3. Copies the journals with the same ids, in one transaction. A journal already in the target with the same lines is skipped; a different one, or the same reference under another id, refuses the whole copy.
4. Compares the two cells by the sum: number of journals and lines, sum and line count per account and currency, the balance table, the trial balance per currency (it must be zero) and a SHA-256 of all of it. Any difference aborts.
5. Flips the placement: opens the target, leaves a permanent `moved` fence on the source and records the new cell.

Aborting (on a difference, on a refused copy or with `cells abort`) unfreezes the tenant on the source and leaves it there, with nothing changed. The copies left in the target cannot be deleted (the book only grows), stay fenced and unused, and a new attempt only adds what is missing. Running the migration again continues an interrupted migration or answers that the tenant is already in the cell.

## Keycloak

`make up-identity` starts Keycloak 26 with the `lab` realm imported from `infra/keycloak/lab-realm.json`.

- Client `lab-web`, protocol mappers for `tenant`, `role` (flat list) and `aud=lab`, plus the `basic` scope for the `sub`.
- Demo users (password `demo-password-123`): `ana-uk`, `bruno-us`, `carla-br` (customers), `ops-uk` (operator), `admin`.
- The services accept both issuers at the same time. A policy scheme picks the validator from the token's `iss`: Keycloak (JWKS) or the internal one (HS256, used between services). A malformed token falls to the internal one and gets 401, never 500.
- To wire it up in the containers: fill in `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` and `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` in `.env`.

## How it was proven

- Tenant isolation tests in Accounts, Identity and Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- Ledger: `LedgerTenantCatalogTests` (integration) proves 403 for an unknown and a disabled tenant on every write and read route, 422 for a currency outside the list without moving money, a known tenant working as before, and that tenant `us` cannot read the wallet, statement, deposit, card or trial balance of `uk`. `TenantBankTests` proves the same for payouts. `TenantCatalogTests` (unit) proves the refusal in the four commands and on the card network.
- Tenant settings: `TenantSettingsAccessTests` proves that the `uk` operator gets 404 when asking for `us`.
- Cells, against real Postgres with one database per cell (`LedgerCellTests`, 13 tests): `uk` in `shared` and `whale` in `whale-1` write to different databases; with the journal table of `whale-1` locked, 20 `uk` writes go through (the slowest took 13 ms in the local run, the test bound is 2 s) while 2 whale writes wait and 8 get 503 `ledger.cell_saturated`; without the cell bulkhead, the same lock makes the neighbor get 503 `service_saturated`; a cell with a short timeout fails only its own writes and counts the error with `cell=whale-1`; no tenant reads journals of another cell; a write of a migrating tenant gets 503 with `Retry-After`, and the cell fence refuses the write even when the router still thinks the tenant is active; the migration copies everything and both cells give the same digest; with 4 concurrent writers during the migration, each write was booked once in the new cell or got 503, and the final balance matches the sum of the accepted ones; a copy that does not add up aborts and leaves the tenant on the source with the same digest; a migration interrupted in the middle of the copy continues and copies only what is missing; a placement recorded in a removed cell stops startup; two cells as two schemas of the same database also stay apart.
- `CellPlacementTests` (unit, 16 cases): configurations that stop startup, a tenant without a cell in `shared`, routing per cell, write refusal during migration with reads kept, the metric with the cell, and the money rules intact when running on cells.
- 5 tests against the real Keycloak (`KeycloakTests`) and 1 for staff roles (`KeycloakStaffTests`), enabled by `LAB_KEYCLOAK_URL`.
- In the containers: a Keycloak token opens a GBP account (201) and a garbage token gets 401.

## What is not proven

- Checkout and Orders are still isolated by customer owner, not by tenant.
- There is no stream per tenant. Outside the ledger, the isolation is at the application and read model level, not at the storage level.
- Cells isolate only the ledger journals. The deposit, card and payout streams, the ops queue, idempotency and the placement directory stay shared, so a moved tenant still depends on the common control database and EventStoreDB.
- Compose, Kubernetes and the public demo run without `Ledger:Cells`: one store. Cells were proven in tests, with databases on the same Postgres server. Separate servers, separate credentials per cell and replicas on different machines were not tested.
- The migration reads the whole tenant into memory and copies in one transaction. It was not measured with a really large tenant, and the tenant cannot write during the whole copy.
- Reads during the migration come from the source; after the flip, a replica with a stale cache may read the frozen source for up to `Ledger:Placement:CacheSeconds`. The write is always refused in that case; the stale read was not measured.
- The cell bulkhead applies to writes. A read on a locked cell waits until that cell's command timeout, using only that cell's pool; this has no test of its own.
- `Disabled` is honored only by the ledger and by account opening in Accounts. Login in Identity, transfers and the other Accounts routes do not read the field.
- The ledger does not apply the catalog's `MaxOperation` or `KycRequired`.
- A resource of a disabled tenant read by a platform service: the path exists in the code, but no test creates the resource before disabling the tenant.
- The users and the realm are for demonstration. There was no key rotation, no MFA in Keycloak and no federation.
