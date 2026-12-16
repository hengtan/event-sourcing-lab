# API changelog

This page tells you when a published contract in `contracts/openapi/` changed in a way that can break your client, and what to do about it. Additive changes, such as a new endpoint, a new optional request field or a new response field, never show up here, so a client that ignores unknown fields can upgrade without reading anything. Since the CI gate went live, every break it finds turns its check red until the pull request adds an entry here. The check is not a required status check on `main` yet, so a red check does not stop a merge by itself: the record is complete only as long as nobody merges past it.

Portuguese version: [../API-CHANGELOG.md](../API-CHANGELOG.md).

## How the gate decides

The `api-contracts` workflow (`.github/workflows/api-contracts.yml`) runs `scripts/openapi-breaking.py` on every pull request. It compares each contract with the same file on the branch the pull request merges into and judges every change by the direction the data travels:

| Where | Breaks a client | Does not break |
|---|---|---|
| Document, path, operation | A removed contract, path or operation, a removed success status, a renamed `operationId`, a new authentication requirement | A new contract, path or operation; a removed error status |
| Parameters and request body (what you send) | A removed field or parameter, optional ones included, a new required one, an optional one that became required, an enum that lost a value or appeared, a type, an array `items` schema or an `additionalProperties` schema that appeared where anything was accepted, a tighter `maxLength`, `minLength`, `maximum`, `minimum`, `maxItems`, `minItems` or `pattern`, `null` no longer accepted, a changed type or format | A new optional field or parameter, an enum that gained a value, a looser limit, `int32` widened to `int64`, `integer` widened to `number` when the format stays the same |
| Response body and headers (what you read) | A removed field or header, a required field that became optional, a field that may now be `null`, an enum that gained a value or was removed, a removed array `items` or `additionalProperties` schema, a changed type or format | A new field, even a required one, an enum that lost a value |

A renamed path parameter (`/payments/{id}` to `/payments/{paymentId}`) is the same operation, because the wire format does not change.

The .NET contracts always pair `integer` with `int32` or `int64` and `number` with `double`, so widening `integer` to `number` there also changes the format, and the gate reports that as a break. Dropping an optional query parameter counts as a break too, since an old client still sends it; that is deliberately conservative.

## Shipping a break on purpose

The check stays red until the pull request carries both parts of the override:

1. The `api-breaking-change` label. Adding or removing it reruns only this check.
2. A new entry in this file that names every contract the change breaks, by its file name (`transfers`, `ledger`, `accounts`), with what changed, why, and how a client migrates.

Before a removal, the policy is to deprecate first. Mark the operation `deprecated: true` in the contract and add an entry here with the date after which it may go away, the sunset date, at least 90 days later. The removal then merges after that date, with the label and an entry of its own. The gate already says in its output whether a removed operation was deprecated first. The `Deprecation` and `Sunset` response headers that would tell a running client the same thing are not wired into the services yet, so today the contract and this page are the only signal.

## What the gate does not cover

- It compares the committed contracts. The `contracts-and-front` job in `ci.yml` is what keeps them equal to what the services generate, so a code change without `make openapi` fails there, not here.
- A change in behaviour that keeps the same shape, such as a new error code in `title` or a different business rule, never reaches the contract and passes.
- Two cases are handled conservatively: a looser limit in a response passes, and a composition (`allOf`, `oneOf`, `anyOf`) with a different number of schemas always counts as a break.
- A push to `main` runs only the gate's tests, because there is no label to read there; the decision belongs to the pull request.
- The check is not a required status check: the `main` ruleset requires a pull request and the two aggregate checks, `ci-ok` and `docs-ok`, but this gate runs in its own workflow and isn't one of them, so a red gate warns and the reviewer decides. Making it required is a repository setting, not a code change, and it isn't on yet.
- Security requirements are compared by scheme name, so tighter OAuth scopes would pass. Every contract uses a bearer token today, so nothing depends on scopes yet.
- The workflow runs the copy of `scripts/openapi-breaking.py` that the pull request carries, so a pull request can loosen the gate in the same change. Review a diff to the script or to the workflow as a change to the gate itself.
- The override accepts any added line in this file that names the contract. The label still needs a person, so the check can't be satisfied by accident.

## Running it locally

`make api-breaking` compares your working tree with the merge base of `origin/main`, and `make api-breaking-test` runs the gate's tests. They build a throwaway repository with a base commit and a pull request commit to prove that a removed field and a narrowed enum turn the gate red, that a new optional field passes, and that the override needs both the label and the entry.

## Entries

### Deny by default on the checkout services

Contracts: `inventory`, `antifraud`, `invoices`, `notifications`, `payments`.

- What changed: six operations that were anonymous now require a bearer token, `GET /stock/{sku}`, `PUT /stock/{sku}`, `GET /flags/{orderId}`, `GET /invoices/{orderId}`, `GET /notifications/{orderId}` and `GET /payments/{orderId}`. `PUT /stock/{sku}` also requires a staff role, so a customer token gets 403.
- Why: every route on a host built on the shared web stack is now denied unless it declares otherwise, and these reads and the stock write were open by omission, not by decision.
- How a client migrates: send the same `Authorization: Bearer` token the other contracts already take. Through the BFF nothing changes for a signed-in customer reading these resources; only staff can set stock.

### Before the gate

Running the gate over the history of `contracts/openapi/` finds four commits that would have needed an entry. They are listed so the record starts complete:

- `accounts`, `GET /tenant-admin/analytics`: `totalMinor`, `priorTotalMinor` and `totalDeltaMinor` changed from integer to string (commit `e7a7e5a`).
- `identity`, `POST /customers`: the documented success response changed from 201 to 202 (commit `efc0695`).
- `accounts`, `transfers`, `orders`: 16 operations started to require a bearer token when Identity arrived (commit `7f12c64`).
- `accounts`, `POST /admin/projections/{name}/rebuild`: the `X-Admin-Key` header became a required parameter (commit `4d33c80`).
