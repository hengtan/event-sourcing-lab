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

## Where the tenant passes through

1. **Token:** the `tenant` claim. Keycloak issues it from a user attribute, and the internal issuer writes it into the JWT.
2. **Command and event:** `AccountOpened` carries `TenantId`. Old events without the field are still readable (tolerant reader), so there was no version bump.
3. **Read model:** `AccountView.TenantId`, filtered on every query.
4. **Calls between services:** the `ServiceTokenHandler` uses the tenant from the context (`TenantContext`, AsyncLocal), so a saga step of tenant `uk` cannot reach an account of `us`.

## Access rules

- An account of another tenant returns a **404 identical to the one for a nonexistent account**, with the same code `aggregate.not_found`. Guessing an id confirms nothing.
- Inside the tenant, a customer only acts on their own account (403 `account.forbidden`). Operator and administrator see the whole tenant. The platform service has no tenant claim.
- The account currency must be the tenant's currency (422 `account.currency_not_allowed`).
- `GET /tenants/{id}/settings` is for staff only (401 without a token, 403 for a customer).

## Keycloak

`make up-identity` starts Keycloak 26 with the `lab` realm imported from `infra/keycloak/lab-realm.json`.

- Client `lab-web`, protocol mappers for `tenant`, `role` (flat list) and `aud=lab`, plus the `basic` scope for the `sub`.
- Demo users (password `demo-password-123`): `ana-uk`, `bruno-us`, `carla-br` (customers), `ops-uk` (operator), `admin`.
- The services accept both issuers at the same time. A policy scheme picks the validator from the token's `iss`: Keycloak (JWKS) or the internal one (HS256, used between services). A malformed token falls to the internal one and gets 401, never 500.
- To wire it up in the containers: fill in `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` and `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` in `.env`.

## How it was proven

- Tenant isolation tests in Accounts, Identity and Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- 5 tests against the real Keycloak (`KeycloakTests`) and 1 for staff roles (`KeycloakStaffTests`), enabled by `LAB_KEYCLOAK_URL`.
- In the containers: a Keycloak token opens a GBP account (201) and a garbage token gets 401.

## What is not proven

- Checkout and Orders are still isolated by customer owner, not by tenant.
- There is no stream per tenant. The isolation is at the application and read model level, not at the storage level.
- The users and the realm are for demonstration. There was no key rotation, no MFA in Keycloak and no federation.
