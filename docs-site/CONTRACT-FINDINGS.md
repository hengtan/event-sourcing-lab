# Contract findings

Schemathesis 4.4.4 against the real services, with `tests/contract/run.sh`. These are deviations between `contracts/openapi/*.json` (generated from the code) and what the services do. None of them was silenced: `known-findings.json` lists the classes, and the run fails when a class appears or disappears.

## 1. A malformed X-Correlation-Id ends in a 500 (real bug, not fixed here)

`src/BuildingBlocks/Lab.Web/LabWebExtensions.cs` copies the incoming `X-Correlation-Id` into the response header without checking it. A value with a control character (for example `a` followed by byte 0x01) makes Kestrel refuse to write the response header and the service answers 500. It reproduces on `GET /health` of every service:

```bash
curl -i -H $'X-Correlation-Id: a\x01b' http://localhost:5080/health
```

The same value also flows into logs, events and outbox rows, so it should be validated (for example `^[A-Za-z0-9._:-]{1,64}$`, generating a new id otherwise). The contract declares the header as any string, which is why Schemathesis finds it as "Server error". `tests/contract/correlation.test.mjs` pins it as a `todo` test: it runs on every build, reports the failure, and turns green when the code is fixed.

## 2. Empty error bodies where the contract promises problem+json

Many 4xx answers come from the framework (invalid UUID in a path gives a bare 404, malformed bodies and rejected headers give a bare 400, a missing token gives a bare 401) with no body and no `Content-Type`, while the contract lists `application/problem+json`. Schemathesis reports this as "Missing Content-Type header" and "JSON deserialization error" on all eleven services.

## 3. Schemas that accept what the services reject

The schemas say `string` where the code requires an e-mail, a non-empty token, a positive amount or a known currency, so a schema-valid request such as `{"email": "", "password": ""}` gets a 422 or 400. Schemathesis reports "API rejected schema-compliant request" on every service. The fix is to add `format`, `minLength`, `minimum` and `enum` where the handlers validate.

## 4. Undeclared statuses

The overlay authors found, reading the handlers, statuses that the contracts do not list: 400 `account.invalid_amount` on deposit, withdraw and transfer-out, 422 `account.currency_not_allowed` on open account, 404 on start transfer and on the wallet reads, 422 `identity.totp_not_started` on confirm TOTP. See the descriptions in the reference, which follow the code.

## 5. Other classes

- `Missing header not rejected` (accounts, orders, transfers): a missing `Idempotency-Key` is answered 401 or 403 before the header is checked, because authentication runs first. This is arguably correct and the check is strict.
- `Unsupported methods` (bff): `PUT /bff/session` is reported by Schemathesis as not handled the way an unsupported method should be (see tests/contract output).

## Documentation and code that disagree

- `AGENTS.md` and `docs/LEDGER.md` say money is `long` in minor units. The Accounts and Transfers services use `decimal`, and the contract types amounts as `number` (`double`). The reference describes what the code does.
- `PUT /stock/{sku}` and the read routes of inventory, payments, invoices, notifications and antifraud declare no Bearer requirement and the code has no check. `getTenantSettings` does not call the tenant check, so any operator reads any tenant.
