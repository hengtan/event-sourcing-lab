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
- 5 tests against the real Keycloak (`KeycloakTests`) and 1 for staff roles (`KeycloakStaffTests`), enabled by `LAB_KEYCLOAK_URL`.
- In the containers: a Keycloak token opens a GBP account (201) and a garbage token gets 401.

## What is not proven

- Checkout and Orders are still isolated by customer owner, not by tenant.
- There is no stream per tenant. The isolation is at the application and read model level, not at the storage level.
- `Disabled` is honored only by the ledger and by account opening in Accounts. Login in Identity, transfers and the other Accounts routes do not read the field.
- The ledger does not apply the catalog's `MaxOperation` or `KycRequired`.
- A resource of a disabled tenant read by a platform service: the path exists in the code, but no test creates the resource before disabling the tenant.
- The users and the realm are for demonstration. There was no key rotation, no MFA in Keycloak and no federation.
