# Contract findings

Schemathesis 4.4.4 against the real services, with `tests/contract/run.sh`. These are deviations between `contracts/openapi/*.json` (generated from the code) and what the services do. None of them was silenced: `known-findings.json` lists the classes, and the run fails when a class appears or disappears.

## 1. A malformed X-Correlation-Id ended in a 500 (fixed)

`src/BuildingBlocks/Lab.Web/LabWebExtensions.cs` copied the incoming `X-Correlation-Id` into the response header without checking it. A value with a control character (for example `a` followed by byte 0x01) made Kestrel refuse to write the response header and the service answered 500. It reproduced on `GET /health` of every service:

```bash
curl -i -H $'X-Correlation-Id: a\x01b' http://localhost:5080/health
```

The middleware now goes through `CorrelationContext.Accept`: an id of 1 to 64 characters from `A-Za-z0-9._:-` is kept as sent, anything else (control characters, spaces, a value that is too long, empty) is replaced by a new id, so nothing unvalidated reaches logs, events or outbox rows. The contract still declares the header as any string, which is how Schemathesis kept generating it. `tests/contract/correlation.test.mjs` is no longer a `todo`: it runs on every build and fails if a service answers 5xx again. The `Server error` class left the intermittent list of the four services that had it in `known-findings.json`, so the ratchet fails if it comes back.

## 2. Empty error bodies where the contract promises problem+json (fixed in the application, not in Kestrel)

Many 4xx answers used to come from the framework (invalid UUID in a path gave a bare 404, a malformed body a bare 400, a missing token a bare 401) with no body and no `Content-Type`, while the contract lists `application/problem+json`. `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` now writes the problem document for any 4xx or 5xx that leaves the pipeline bare, with a stable code in `title` (`request.invalid`, `auth.unauthenticated`, `auth.forbidden`, `route.not_found`, `request.method_not_allowed`, `request.unsupported_media_type`, or `http.{status}` for the rest), and the contracts now declare that body on the 401 and 403 that named none. `FrameworkProblemsTests` proves each status.

Schemathesis still reports "Missing Content-Type header" and "JSON deserialization error" on all eleven services, and that is expected: every empty 400 left in the run carries a header value Kestrel refuses, an `X-Correlation-Id` with a control or non-ASCII character or, where the report masks the value, an `Idempotency-Key` on a request with nothing else the application could refuse. Kestrel answers those before the application pipeline runs, so no middleware can write a body. The classes stay in `known-findings.json` for that reason only. Declaring a `pattern` on those headers would not help, because the service replaces an invalid correlation id instead of refusing it, and the negative run would then report the header as accepted.

Fixing the empty bodies also unmasked two cases the empty 400 used to hide, both fixed at the source:

- `PUT /stock/{sku}` with `{}` answered 200 and set the stock to zero, because a missing `int` defaults to 0. `available` is now `[JsonRequired]` (`SetStockRequestTests`), so the body is a 400 `request.invalid`.
- Identity's password reset routes answered 429 to the negative run, because their per-address limits (3 and 10 a minute) had no Compose variable and the CI could not raise them like the other Identity limits. `RATE_LIMIT_PASSWORD_RESET_REQUEST_PERMIT` and `RATE_LIMIT_PASSWORD_RESET_PERMIT` now exist with the same defaults, and the CI environment raises them.

## 3. Schemas that accept what the services reject

The schemas say `string` where the code requires an e-mail, a non-empty token, a positive amount or a known currency, so a schema-valid request such as `{"email": "", "password": ""}` gets a 422 or 400. Schemathesis reports "API rejected schema-compliant request" on every service. The fix is to add `format`, `minLength`, `minimum` and `enum` where the handlers validate.

## 4. Undeclared statuses

The overlay authors found, reading the handlers, statuses that the contracts do not list: 400 `account.invalid_amount` on deposit, withdraw and transfer-out, 422 `account.currency_not_allowed` on open account, 404 on start transfer and on the wallet reads, 422 `identity.totp_not_started` on confirm TOTP. See the descriptions in the reference, which follow the code.

## 5. Other classes

- `Missing header not rejected` (accounts, orders always; transfers only on some runs, it showed in CI and not locally): a missing `Idempotency-Key` is answered 401 or 403 before the header is checked, because authentication runs first. This is arguably correct and the check is strict.
- `Unsupported methods` (bff): `PUT /bff/session` is reported by Schemathesis as not handled the way an unsupported method should be (see tests/contract output).

## Documentation and code that disagree

- `AGENTS.md` and `docs/LEDGER.md` say money is `long` in minor units. The Accounts and Transfers services use `decimal`, and the contract types amounts as `number` (`double`). The reference describes what the code does.
- `PUT /stock/{sku}` and the read routes of inventory, payments, invoices, notifications and antifraud used to declare no Bearer requirement and the code had no check. Fixed: authorization is deny by default (a `FallbackPolicy` that requires an authenticated caller), `setStock` requires a staff token and answers 403 to a customer, the reads require a token, and the five contracts now declare Bearer with 401 and 403. `EndpointAuthorizationRules` in `tests/Architecture` walks every route of the twelve hosts built on `Lab.Web` or `Lab.Auth` and fails on one without authorization metadata. `run.sh` now calls inventory with the operator token so the staff write is still exercised, and Schemathesis ran against these routes in CI after the change: its `Unsupported methods` check failed on the first version, which answered 401 to a method a route does not serve, and passes now that the 405 is kept. The reads still don't check that the order belongs to the caller.
- `getTenantSettings` used to skip the tenant check, so any operator read any tenant. Fixed: an operator now reads only its own tenant and another tenant answers 404 `tenant.not_found`, while an admin without a tenant claim reads any (`TenantSettingsAccessTests`). `known-findings.json` was left as it was: `run.sh` calls Identity with a customer token, which still gets 403 on this route, so this fix is not on the path the run exercises, and the Schemathesis run was not repeated for it. The proof of the tenant check is the test, not the contract run.
