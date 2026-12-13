---
title: Accounts
lead: Customer accounts as event streams. The balance is the sum of the events.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs-site/openapi-examples/accounts.json
  - src/Services/Accounts
---
## Fundamentals

An account is an aggregate stored as a stream in EventStoreDB. The aggregate decides, and the append succeeds only if the stream is still at the revision the aggregate read. A concurrent writer gets a conflict and retries.

Reads never touch the stream. A subscription builds a MongoDB read model, and a hot cache sits in front of it. The account currency must be the currency of its tenant and a supported ISO 4217 code. An amount must be exact in that currency: a fraction of a cent, or a decimal in yen, is refused before any event is written.

## Implementation guide

Open an account, then deposit into it. Writes need an `Idempotency-Key` header, and every unsafe call through the gateway needs `X-Lab-Csrf: 1`.

@example accounts openAccount

@example accounts deposit

@operations

## Events

The stream holds `AccountOpened`, `MoneyDeposited`, `MoneyWithdrawn`, `MoneyTransferred` and `CardPurchaseAuthorized`. `AccountOpened` carries the tenant. Older events without that field are still readable, so no version bump was needed.

Projections consume the stream to build the read model and the account journal. Both can be deleted and rebuilt by replay.

## Errors and troubleshooting

Business refusals use stable codes: `account.not_found`, `account.forbidden`, `account.insufficient_funds`, `account.invalid_amount`, `account.currency_not_allowed`, `account.invalid_currency`, `account.currency_mismatch` (a transfer between two currencies) and `account.same_account`. Opening an account with a token of an unknown or disabled tenant answers 403 `tenant.unknown` or `tenant.disabled`. Amount checks shared with the ledger use `money.too_many_decimals` and `money.out_of_range`.

An account of another tenant answers `account.not_found`, the same as one that does not exist. A 429 carries `Retry-After`: its title is `rate_limited` when this caller went over its own limit and `tenant_quota_exceeded` when the whole tenant spent its shared write quota. A 503 `service_saturated` means every write slot was busy for a second.

## Scope and limits

Isolation between tenants is in the application and the read model. There is no stream per tenant. A projection that has not caught up is reported as lagging by reconciliation, not as an error.
