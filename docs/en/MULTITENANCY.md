# Multi-tenancy and Keycloak

Portuguese original: [../MULTITENANCY.md](../MULTITENANCY.md)

> **In plain words**
>
> - A tenant is one customer organization of the platform, which here means a partner bank. Each tenant has its own currency, time zone and language.
> - The tenant travels with every request, from the login token all the way down to the stored data, so one bank can never see another bank's data.
> - If you ask for something that belongs to another tenant, you get the same "not found" answer you'd get for something that doesn't exist, so you can't even confirm it's there.
> - Login can come from Keycloak (a standard identity server) or from the lab's own token issuer. The document ends with what isn't proven yet.

This page shows how each partner bank becomes an isolated tenant: the tenant travels from the token to the projection, and crossing that boundary never reveals that the other tenant's data exists. It also covers how a large tenant's ledger moves to a database of its own, and how Keycloak plugs in as a token issuer.

## What a tenant is here

| Tenant | Currency | Time zone | Language |
|---|---|---|---|
| `default` | BRL | America/Sao_Paulo | pt-BR |
| `uk` | GBP | Europe/London | en-GB |
| `us` | USD | America/New_York | en-US |
| `br` | BRL | America/Sao_Paulo | pt-BR |

Configuration is hierarchical, from platform to tenant to product (`TenantCatalog`, project `Lab.Tenancy`), and that's where currency, time zone, language, the per-operation limit and the KYC requirement come from.

The time zone is an IANA id such as `America/Sao_Paulo`, and the catalog resolves it as soon as it loads. If a tenant names a zone the host doesn't know, the service refuses to start, because failing at startup beats grouping the bank's numbers in the wrong calendar later on. `TenantCatalog.TimeZoneOf(tenant)` returns the resolved zone and falls back to the platform zone for an unknown tenant, the same way the currency does. Today the tenant analytics are what reads it, cutting weeks on the bank's wall clock ([TENANT-ANALYTICS.md](TENANT-ANALYTICS.md)).

The catalog also says whether a tenant is switched on and which currencies it can book in:

- `Disabled: true` switches the tenant off. Its data stays put, but every service that honors the catalog refuses it.
- `AllowedCurrencies` lists the currencies the tenant may book in, and without a list there's no currency restriction. In the demo, `uk` books only in GBP, `us` only in USD and `br` only in BRL, while `default` has no list.
- `TenantCatalog.Admit(tenant, currency)` is the single gate, and it fails closed: an unknown tenant gets 403 `tenant.unknown`, a disabled one gets 403 `tenant.disabled`, and a currency outside the list gets 422 `tenant.currency_not_allowed`. The answer is always `application/problem+json`, with the code in `title`.

The list is a new field rather than a reuse of `Currency` because the two mean different things. `Currency` is the bank's home currency, used for display and for opening accounts, whereas the list is the licence to book. Keeping them apart lets you configure a bank with wallets in more than one currency without changing what `Currency` means, and a tenant without a list behaves exactly as before.

## Where the tenant passes through

1. **Token:** the `tenant` claim. Keycloak issues it from a user attribute, and the internal issuer writes it into the JWT.
2. **Command and event:** `AccountOpened` carries `TenantId`. Old events without the field are still readable (tolerant reader), so there was no version bump.
3. **Read model:** `AccountView.TenantId`, filtered on every query.
4. **Calls between services:** the `ServiceTokenHandler` takes the tenant from the context (`TenantContext`, AsyncLocal), so a saga step for tenant `uk` can't reach an account in `us`.

## Access rules

- An account in another tenant returns a **404 identical to the one for a nonexistent account**, with the same code `aggregate.not_found`, which means guessing an id confirms nothing.
- Inside a tenant, a customer can only act on their own account (403 `account.forbidden`), while operators and administrators see the whole tenant. The platform service has no tenant claim.
- The account currency must be the tenant's currency (422 `account.currency_not_allowed`).
- An `Idempotency-Key` is scoped by tenant and by caller. Two tenants, or two customers of the same tenant, that pick the same key make two independent writes: neither gets the other one's stored result, nor a 422 `idempotency.key_reuse` because of it ([GATEWAY.md](GATEWAY.md#keys-scoped-by-tenant-and-by-caller)).
- `GET /tenants/{id}/settings` is for staff only (401 without a token, 403 for a customer). An operator can only read their own tenant, and asking for another one answers 404 `tenant.not_found`, the same as for a tenant that doesn't exist. A platform admin, who has no tenant claim, can read any of them.

## Transfers: a key never crosses tenants or customers

Until this fix, the id of a transfer saga was the `Idempotency-Key` itself, with no scope at all. So a `POST /transfers` that reused another tenant's key, or another customer's key in the same tenant, got the existing saga back, accounts, amount and status included, and it also blocked the owner's key, because the owner's transfer never got to start. `GET /transfers/{id}` and the stream only checked the tenant, so any customer of the tenant could read someone else's transfer if they knew the id. `TransferKeyScopeTests` was written before the fix and failed in both scenarios, because the second caller got the first caller's `transferId`.

Now the id comes from `DerivedId.For("transfer", "<tenant>/<caller>", key)`, the same design Accounts uses to open an account. That means:

- A retry from whoever sent the key lands on the same id and returns the same transfer and the same receipt code, including through the waiting room, whose ticket is bound to the derived id.
- Another tenant, or another customer of the same tenant, sending the same key lands on a different id and gets an independent transfer with a receipt code of its own.
- The id is no longer the key, so callers read `transferId` from the response (or the `Location` header), never from the key. The console, `scripts/seed-demo.py` and `scripts/smoke-public.py` already read it from the response; `scripts/demo.sh`, the load test and one console end-to-end test were updated.
- `GET /transfers/{id}` and `GET /transfers/{id}/stream` show a transfer only to the caller that started it, to a service of the same tenant and to a platform service. Everyone else gets the same `404 transfer.not_found` as an id that doesn't exist. The owner is stored in the saga context (`TransferContext.Owner`), and `GET /receipts/{code}` checks that owner too.

### Sagas stored before the fix

There is no data migration. Old sagas keep the key as their id and have no owner field, and the service handles them when it reads:

- The owner of an old saga is the one on its receipt (`transfer_receipts`). That owner's retry with the same key finds the old saga and returns it, so a retry that spans the deploy doesn't open a second transfer. Any other caller with the same key gets a new transfer under the derived id.
- An old saga with no receipt, which means one from before receipt codes existed, has no known owner. Only services of the tenant and platform services can see it, and a retry of its key opens a new transfer.

## Ledger and catalog

`Lab.Ledger` admits the tenant in two layers:

1. **Every ledger route** (wallet, statement, term deposit, card, payout, operations and trial balance) goes through a filter that admits the token's tenant before it runs. A token for an unknown or disabled tenant gets 403, on reads and writes alike.
2. **Every command that starts a money movement** (`FundWalletCommand`, `OpenDepositCommand`, `AuthorizeCardCommand`, `RequestPayoutCommand`) calls `Admit(tenant, currency)` before any journal is posted. That also covers authorizations that arrive from the card network, which don't go through HTTP.

A resource read by id (deposit, card, payout) still answers 404 `aggregate.not_found` to another tenant. When the reader is a platform service, the resource's own tenant gets admitted too, so a resource that belongs to a disabled tenant answers 403.

## Cells: the whale tenant's ledger in another database

Isolating tenants in the application doesn't fix the noisy neighbor. If every tenant writes to the same Postgres, one large tenant that locks a table or fills the pool slows everyone down. That's why the ledger is split into **cells**: each cell is a journal store of its own (a Postgres database or a schema) with its own connection pool and write bulkhead, and each tenant lives in exactly one cell.

- The placement map lives in the catalog. `Tenants:{id}:Settings:Cell` says where a tenant starts, and without the field it stays in the `shared` cell. Cells come from `Ledger:Cells:{name}:ConnectionString`, with optional `Schema` and `MaxConcurrentWrites` (default 64). Without `Ledger:Cells`, the ledger runs a single store, as before.
- Startup fails closed. If a tenant points at a cell that doesn't exist, a cell has no connection string, a name is invalid, two cells point at the same database and schema, cells are configured without the control database (`Postgres:ConnectionString`), or a recorded placement points at a removed cell, the service refuses to start and the message names the tenant and the cell.
- The domain never knows. Handlers still talk to `IJournalStore`, and `CellRoutedJournalStore` finds the tenant (in the journal, the account name or the argument), resolves the cell and talks only to that cell's store. No read path joins two cells.
- Each cell gets its own bulkhead. The process has a single write capacity (`Capacity:WriteConcurrency`) shared by every tenant, so without the cell bulkhead, writes stuck on a locked cell would take every slot and the neighbor would get 503 `service_saturated`, which the test shows happening. With the bulkhead, the locked cell holds at most `MaxConcurrentWrites` slots, and its next writes get 503 `ledger.cell_saturated` straight away, with `Retry-After`.
- Placement is recorded. A migration writes the new cell to the placement directory (`ledger_placements`, in the control database, with an insert-only history), and the answer is cached for `Ledger:Placement:CacheSeconds` (default 2). A stale cache can't put money in the wrong place, because the old cell keeps a fence that refuses the tenant and the router asks again.

### Migration between cells

`dotnet Lab.Ledger.Api.dll cells move TENANT CELL` runs with the same configuration as the service, and so do `cells list`, `cells checksum TENANT` and `cells abort TENANT`. A move takes five steps:

1. It marks the tenant `migrating` in the directory. From then on, every write for the tenant gets 503 `ledger.tenant_migrating` with `Retry-After: 2`, and reads keep going to the source cell.
2. It freezes the tenant in both cells. The fence is a row in `ledger_tenant_fences` written under an exclusive advisory lock on the tenant, and every write takes the same lock in shared mode and reads the fence inside its own transaction. So the freeze waits for in-flight writes to finish, and no new write gets in after it, not even one from a replica with a stale cache.
3. It copies the journals with the same ids, in one transaction. A journal that's already in the target with the same lines is skipped, but a different one, or the same reference under another id, makes the whole copy fail.
4. It compares the two cells by the sum: number of journals and lines, sum and line count per account and currency, the balance table, the trial balance per currency (which must be zero) and a SHA-256 over all of it. Any difference aborts.
5. It flips the placement: it opens the target, leaves a permanent `moved` fence on the source and records the new cell.

Aborting, whether because of a difference, a refused copy or `cells abort`, unfreezes the tenant on the source and leaves it there with nothing changed. The copies left in the target can't be deleted (the book only grows), so they stay fenced and unused, and a new attempt only adds what's missing. Running the migration again either resumes an interrupted one or tells you the tenant is already in the cell.

## Per-tenant event feed

If you integrate with a tenant and missed broker deliveries, or you're just getting started, you need a way to fetch what happened in your tenant again. That's what `GET /v1/events?after=<cursor>&limit=<n>` on Accounts is for: it returns the events of every account in the tenant, in order, one page at a time.

- The reader is a service token bound to the tenant, or staff of that tenant. A customer gets a 403 `events.forbidden`, because it would see other customers' money, and so does a platform token, since it doesn't say whose feed it wants. An unknown or disabled tenant gets the catalog's 403.
- Each item is the same envelope Accounts publishes on the `accounts.events` topic, built by the same `AccountIntegrationMapper`, with its `cursor` next to it. The `eventId` is the domain event id, stable across deliveries, and it's what you use to drop duplicates. The feed adds no field to what the broker already carries, and the event payload keeps its hand-picked fields (`holderId` and `currency` on opening; amount, reference and merchant on money movements).
- Delivery is at least once. Resuming from an older cursor returns the following events again, with the same ids, and an empty page hands back the same cursor, so you can ask again from there.
- `limit` goes from 1 to 500 and defaults to 100; anything else is a 400 `events.invalid_limit`. The response carries `next` and `hasMore`.
- The cursor is opaque: base64url of a version, a short hash of the tenant and the last position seen. A malformed cursor and a cursor issued to another tenant get the same 400 `events.invalid_cursor`, and the cursor doesn't carry the tenant name in plain text.

### Where the feed reads from

There were three possible sources, and the feed uses a projection of its own in Mongo.

1. Read `$ce-account` from EventStoreDB and filter by tenant on the fly. The catch is that only `AccountOpened` carries the tenant, so every event would need a lookup of the account's owner, and a page for a small tenant would pay for reading every event the large tenants wrote before it. The cost grows with total traffic rather than the tenant's own, which is the textbook noisy neighbor.
2. An outbox table. Accounts doesn't have one, because EventStoreDB already plays that role (see [DUAL-WRITE.md](../DUAL-WRITE.md)), and adding one just for the feed would mean a second write to keep in step.
3. A projection, `TenantEventFeedProjection`, which subscribes to `$ce-account` like the others and writes each integration event to the `event_feed` collection, keyed by `{tenant}:{position}` with a unique index on `(TenantId, Position)`. Since only `AccountOpened` names the tenant, the projection keeps the account to tenant map in `event_feed_accounts`, and the map, the entry and the checkpoint commit in the same Mongo transaction.

With the third option a page costs one index range scan limited to the caller's tenant, whatever the other tenants do. An event's position in `$ce-account` never changes, so replaying or rebuilding the projection writes the same entries with the same cursors again instead of new ones. The order is the order of `$ce-account`, and the projection applies in order, which means a page never skips an event that would show up later with a lower position.

You pay for it on writes and in storage. Each event costs one more Mongo transaction on top of the four projections that already existed, plus one lookup in the account map. The feed also keeps a copy of every integration event forever, because nothing deletes it. At scale the next steps would be a retention window and a collection, or a database, per large tenant, like the ledger cells. Neither exists yet.

## Keycloak

`make up-identity` starts Keycloak 26 with the `lab` realm imported from `infra/keycloak/lab-realm.json`.

- The client is `lab-web`, with protocol mappers for `tenant`, `role` (flat list) and `aud=lab`, plus the `basic` scope for the `sub`.
- The demo users (password `demo-password-123`) are `ana-uk`, `bruno-us` and `carla-br` (customers), `ops-uk` (operator) and `admin`.
- The services accept both issuers at the same time, because a policy scheme picks the validator from the token's `iss`: Keycloak (JWKS) or the internal one (HS256, used between services). A malformed token falls through to the internal one and gets 401, never 500.
- To wire it up in the containers, set `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` and `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` in `.env`.

## How it was proven

- Tenant isolation has tests in Accounts, Identity and Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- For transfers, `TransferKeyScopeTests` (integration, real Postgres) proves that the same key sent by another tenant, and by another customer of the same tenant, starts an independent transfer with its own accounts, amount and code, that each caller's retry returns its own, that the other customer gets 404 on the `GET`, the stream and the receipt, and that money moves once for each of them. The same test proves the path for old sagas: the receipt owner's retry returns the saga stored under the key, another customer gets their own, and an old saga with no receipt shows up only for a service of the tenant. `TransferStreamTests` and `TransferReceiptTests` now require 404 for another customer of the same tenant.
- In the ledger, `LedgerTenantCatalogTests` (integration) proves 403 for an unknown and a disabled tenant on every write and read route, 422 for a currency outside the list without moving money, that a known tenant works as before, and that tenant `us` can't read the wallet, statement, deposit, card or trial balance of `uk`. `TenantBankTests` proves the same for payouts, and `TenantCatalogTests` (unit) proves the refusal in the four commands and on the card network.
- For tenant settings, `TenantSettingsAccessTests` proves that the `uk` operator gets 404 when asking for `us`.
- Cells were proven against real Postgres, with one database per cell, in `LedgerCellTests` (13 tests):
  - `uk` in `shared` and `whale` in `whale-1` write to different databases.
  - With the journal table of `whale-1` locked, 20 `uk` writes go through (the slowest took 13 ms in the local run, against a test bound of 2 s), while 2 whale writes wait and 8 get 503 `ledger.cell_saturated`. Without the cell bulkhead, the same lock makes the neighbor get 503 `service_saturated`.
  - A cell with a short timeout fails only its own writes and counts the error with `cell=whale-1`.
  - No tenant reads journals from another cell.
  - A write for a migrating tenant gets 503 with `Retry-After`, and the cell fence refuses the write even when the router still thinks the tenant is active.
  - The migration copies everything and both cells produce the same digest. With 4 concurrent writers during the migration, each write was either booked once in the new cell or got 503, and the final balance matches the sum of the accepted ones.
  - A copy that doesn't add up aborts and leaves the tenant on the source with the same digest, and a migration interrupted mid-copy resumes and copies only what's missing.
  - A placement recorded in a removed cell stops startup, and two cells set up as two schemas of the same database also stay apart.
- `CellPlacementTests` (unit, 16 cases) covers the configurations that stop startup, a tenant without a cell landing in `shared`, routing per cell, refusing writes during a migration while reads keep working, the metric carrying the cell, and the money rules staying intact on top of cells.
- The per-tenant event feed is proven in `TenantEventFeedTests`, with 20 unit cases and 4 integration tests against real EventStoreDB and Mongo. Reading 5 at a time while 60 deposits land in tenant A and 60 in tenant B, the reader for A gets A's 62 events in exactly the order they were written, with no repeats, and nothing from B. Resuming from the tenth cursor returns the same rest, and after the projection is rebuilt the cursors and ids stay the same. Another tenant's cursor and a malformed cursor get a 400 `events.invalid_cursor`, `limit` 0 and 501 get a 400, a customer and a platform token get a 403, and an item carries only the fields of the broker envelope.
- There are 5 tests against the real Keycloak (`KeycloakTests`) and 1 for staff roles (`KeycloakStaffTests`), enabled by `LAB_KEYCLOAK_URL`.
- In the containers, a Keycloak token opens a GBP account (201) and a garbage token gets 401.

## What is not proven

- Checkout and Orders are still isolated by the customer who owns the data, not by tenant.
- For transfers, a tenant-bound service can read any transfer in its tenant. That follows `MayActFor` in Accounts, but it hasn't been reviewed case by case.
- An old saga with no receipt doesn't answer its owner's retry after the deploy: the retry opens a new transfer. No test measures whether any such saga is still in flight in a real environment.
- The console end-to-end test and `scripts/demo.sh` were changed to read the id from the response, but they didn't run as part of this change.
- The event feed covers Accounts only. Transfers, Ledger and Checkout publish nothing to it, and nothing pushes webhooks to the integrator: the feed is a way to fetch, not to receive.
- The feed has no retention and no volume test. Paging was proven with a few hundred events per tenant, not millions, and two Accounts replicas projecting into the same Mongo were not tested.
- There's no stream per tenant. Outside the ledger, isolation happens in the application and the read model, not in storage.
- Cells isolate only the ledger journals. The deposit, card and payout streams, the ops queue, idempotency and the placement directory stay shared, so a moved tenant still depends on the common control database and EventStoreDB.
- Compose, Kubernetes and the public demo run without `Ledger:Cells`, on a single store. Cells were proven in tests with databases on the same Postgres server, and separate servers, separate credentials per cell and replicas on different machines haven't been tested.
- The migration reads the whole tenant into memory and copies it in one transaction. It hasn't been measured with a really large tenant, and the tenant can't write for the whole duration of the copy.
- During the migration, reads come from the source. After the flip, a replica with a stale cache may read the frozen source for up to `Ledger:Placement:CacheSeconds`. Writes are always refused in that case, but the stale read hasn't been measured.
- The cell bulkhead applies to writes. A read on a locked cell waits until that cell's command timeout, using only that cell's pool, and that has no test of its own.
- `Disabled` is honored only by the ledger and by account opening in Accounts. Login in Identity, transfers and the other Accounts routes don't read the field.
- The ledger doesn't apply the catalog's `MaxOperation` or `KycRequired`.
- The code has a path for a platform service reading a resource of a disabled tenant, but no test creates the resource before disabling the tenant.
- The users and the realm are for demonstration only, with no key rotation, no MFA in Keycloak and no federation.
