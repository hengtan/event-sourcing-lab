# Error code catalog

Use this page to find every stable error code the services can return, the HTTP status of each one and the file it comes from, so you can branch on the code instead of on the wording of a message. Nobody writes the table below by hand: a script reads the source code and generates it, along with a JSON catalog and a TypeScript type for the client, and CI fails as soon as any of them drifts from the code.

Portuguese version: [../CODIGOS-DE-ERRO.md](../CODIGOS-DE-ERRO.md).

## Where the code shows up

Every error leaves as `application/problem+json` (RFC 9457), and its `title` field carries the stable code. That's the field to branch on, because `detail` is text for people and can change at any time. The same goes for the errors the framework answers by itself, such as a missing token, an unknown route or a body that doesn't bind: they get the `request.*`, `auth.*` and `route.not_found` codes from `FrameworkProblems` (`src/BuildingBlocks/Lab.Web/FrameworkProblems.cs`).

An exception that no handler expected (a null reference, a driver error no service maps) gets a code too. `UnhandledExceptionHandler`, the last exception handler that `AddLabWeb` registers, answers it as a 500 with the title `server.error`, so the framework's default title ("An error occurred while processing your request.") never reaches a client of a service built on `Lab.Web`. The exception still goes to the log, and nothing about it goes into the body. `FrameworkProblemsTests` throws from an endpoint in both Production and Development and checks that the title is `server.error`.

A code takes the form `domain.reason`: lowercase words joined by `_`, segments joined by `.`, as in `account.insufficient_funds`. Eight codes are older than this convention and have no domain (`rate_limited`, `service_saturated`, `tenant_quota_exceeded`, `tenant_quota_unavailable`, `rate_limit_unavailable`, `transfer_queued`, `queue_token_invalid` and `queue_token_expired`). They stay as they are because the console and other clients already depend on them, and the script keeps them on a frozen list, so a new code without a domain fails CI.

The code `http.{status}` is a template rather than a fixed value. It's what the framework answers for a status that has no code of its own, for example `http.408` when Kestrel stops a request body that took too long, or `http.410`. The catalog marks it with `"template": true`, and the TypeScript client never treats it as a literal: `ErrorCode` includes it as `` `http.${number}` `` and `isErrorCode` matches it with `/^http\.\d{3}$/`, so `isErrorCode("http.408")` is true and `isErrorCode("http.{status}")` is false.

## How the catalog is generated

`scripts/error-catalog.py` walks every `.cs` file under `src/` and finds each place that sets the code of an error response:

- the first argument of `Error.Validation(...)`, `Error.NotFound(...)` and the other `Error` factories, and of `new Error(...)`;
- the `title` of `Results.Problem(...)` and the code passed to `LabRateLimiting.Retryable(status, code, ...)`;
- the `code` entry in the extensions of a problem;
- every constant named `Code` or `*Code` whose value has the shape of a code and that the rest of the code base uses.

When the argument is a constant, the script resolves its value, and when it's a call to a method in the same file, such as `FrameworkProblems.CodeFor`, it collects every code that method returns. Any other argument must appear in the `RELAYS` list along with the reason and the number of places in that file where it's used, because all it does is pass on a code set somewhere else (the `error.Code` inside `ToProblem`, for example). That way a code built at run time can't sneak in unseen, not even in a file that already relays one: a new use changes the count and fails CI until someone reviews it. The scanner also skips string and char literals before it strips comments, so a `'"'` in the code doesn't flip a later comment into live code. For the same reason, the four titles that are still sentences instead of codes sit on the `LEGACY_TITLES` list, and a new sentence title fails CI.

The script writes three outputs, all generated:

- `contracts/errors/catalog.json`, the catalog itself, with the code, status, services and source files, plus `"legacy": true` on the frozen flat codes and `"template": true` on `http.{status}`;
- `clients/typescript/src/error-codes.ts`, with the `ErrorCode` type, the `errorCodes` and `errorCodeTemplates` lists and the `isErrorCode` guard, exported by the typed client;
- the table on this page and on the Portuguese one, between the `error-catalog` markers.

Run `make error-catalog` after you add, rename or remove a code, and commit the result.

## What CI checks

The guardrails job runs `python3 scripts/error-catalog.py --check`, which fails when:

- the source answers a code that isn't in the catalog;
- the catalog lists a code that nothing answers any more (a dead code);
- the catalog, the TypeScript type or either table differs from what the source produces;
- a code breaks the format, a new code has no domain, a sentence title isn't on the list, or a dynamic relay isn't declared or is used in more places than `RELAYS` allows;
- an entry in `RELAYS`, `LEGACY_TITLES` or `LEGACY_FLAT` no longer exists in the code, so the exception lists can't rot.

The script's tests (`tests/Scripts/test_error_catalog.py`) run in the same job and build a fake `src/` to prove each of these cases. In the console, a Vitest test (`clients/web/src/lib/errors.test.ts`) checks that every `error.*` key in the Portuguese and English translations names a code from the catalog, so a translation for a code that no longer exists breaks the test. The same file checks that `isErrorCode` accepts `http.408` and refuses the template itself. On the .NET side, `ErrorCatalogTests` reads the `legacy` and `template` flags from the catalog, so the frozen list of flat codes lives only in the script.

## How the contract points at the catalog

The problem schema the contracts publish (`ProblemSchema` in `src/BuildingBlocks/Lab.Web/OpenApiConventions.cs`) describes `title` as the stable code and names `contracts/errors/catalog.json` as the full list. That description appears in every contract under `contracts/openapi/` and in the generated client.

## The HTTP column

The status comes from the place where the code is set. The `Error` factory gives the default (`Validation` is 400, `NotFound` 404, `Conflict` 409, `BusinessRule` 422, `Unauthorized` 401, `Forbidden` 403, `TooManyRequests` 429, `Unavailable` 503 and `Failure` 500), and a `.ToProblem(StatusCodes.StatusNNN)` right after it, an explicit `statusCode:` or the `FrameworkProblems` switch overrides it. The column is empty when the code only reaches the response through a relay, as with `store.unavailable`, which `StoreOutcomeUnknownHandler` answers with a 503. It's also empty for `accounts.refused`, and that's correct: the Transfers gateway uses it as a fallback when Accounts answers without a readable problem, and the saga records only the message of that error, so the code never leaves Transfers as the title of a response.

## What isn't proven yet

- The contract doesn't list, operation by operation, which codes each endpoint can return. It describes `title` and points at the catalog, but there's no `enum` per response.
- When an endpoint relays an `Error` from another layer with a status of its own (`result.Error.ToProblem(503)`, for example), the HTTP column shows the status where the code was set, not the relayed one.
- The `server.error` answer for an unexpected exception holds for the hosts built on `Lab.Web` (`AddLabWeb` and `UseLabWeb`), which are the eleven services under `contracts/openapi/`. The auxiliary hosts that don't use it (the gateway, the legacy monolith, Movements, AgentTools, AlertSink and the fake bank and service bus) still answer an unexpected exception with the framework's default title. A request that Kestrel rejects before the pipeline runs, such as a malformed request line, leaves with an empty body and no code, and an exception thrown after the response has started can't change it.
- The extraction reads the C# as text rather than through the compiler. The exception lists and the script's tests cover the shapes the code uses today, but a new way of building an error has to be taught to the script.

## Catalog

<!-- error-catalog:start -->
| Code | HTTP | Services | Where it comes from |
|---|---|---|---|
| `account.currency_mismatch` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.currency_not_allowed` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `account.forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/AccountOwnerFilter.cs` |
| `account.insufficient_funds` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_amount` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_currency` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_id` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_shard_count` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.not_found` | 404 | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountDirectory.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `account.not_hot` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.route_to_shard` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/Handlers.cs` |
| `account.same_account` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.shard_went_backwards` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `accounts.refused` | - | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs` |
| `accounts.unavailable` | 503 | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountDirectory.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `agent_token.invalid` | 400 | agenttools | `src/Services/AgentTools/Lab.AgentTools.Api/Program.cs` |
| `aggregate.already_exists` | 409 | ledger, shared | `src/BuildingBlocks/Lab.EventSourcing/AggregateExecutor.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/LedgerExecutor.cs` |
| `aggregate.concurrency` | 409 | ledger, shared, transfers | `src/BuildingBlocks/Lab.EventSourcing/AggregateExecutor.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/LedgerExecutor.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs` |
| `aggregate.not_found` | 404 | accounts, ledger, shared | `src/BuildingBlocks/Lab.EventSourcing/AggregateExecutor.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/AccountOwnerFilter.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/StatementExportEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/StatementSearchEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Application/HotAccounts.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/LedgerExecutor.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/PayoutHandlers.cs` |
| `analytics.invalid_currency` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantAnalytics.cs` |
| `analytics.invalid_range` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantAnalytics.cs` |
| `analytics.range_too_long` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantAnalytics.cs` |
| `analytics.tenant_required` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AnalyticsEndpoints.cs` |
| `auth.forbidden` | 403 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `auth.unauthenticated` | 401 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `bank.not_configured` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `bank.statement_unreadable` | 502 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `bank.unavailable` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `bff.body_too_large` | 413 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.identity_unavailable` | 500, 503 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff/SessionService.cs` |
| `bff.invalid_path` | 400 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.invalid_request` | 400 | bff | `src/Services/Bff/Lab.Bff.Host/BffHost.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProblems.cs` |
| `bff.method_not_allowed` | 405 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.session_store_unavailable` | 503 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs` |
| `bff.unknown_route` | 404 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.upstream_timeout` | 504 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.upstream_unreachable` | 502 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `card.already_closed` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `card.capture_too_large` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `card.data_rejected` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/CardData.cs` |
| `card.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `card.merchant_required` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/Account.cs` |
| `card.wrong_state` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `csrf.rejected` | 403 | bff | `src/Services/Bff/Lab.Bff.Host/BffHost.cs`<br>`src/Services/Bff/Lab.Bff/CsrfPolicy.cs` |
| `deposit.cancelled` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `deposit.counterparty_forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `deposit.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `deposit.not_yet_mature` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `deposit.wrong_state` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `events.forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/EventFeedEndpoints.cs` |
| `events.invalid_cursor` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantEventFeed.cs` |
| `events.invalid_limit` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantEventFeed.cs` |
| `evidence.as_of_out_of_range` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.bounds_exceeded` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.currency_invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.revision_invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.target_required` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `export.gave_up` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.idempotency_key_reused` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.invalid_range` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.not_found` | 404 | accounts | `src/Services/Accounts/Lab.Accounts.Api/StatementExportEndpoints.cs` |
| `export.projection_behind` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.range_too_long` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.too_large` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.too_many_rows` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.unavailable` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.unsupported_format` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `fraud_flag.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Antifraud.Host/AntifraudService.cs` |
| `fund_hold.already_closed` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.capture_too_large` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.expired` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.invalid_amount` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.invalid_expiry` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.not_due` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.wrong_state` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fx.amount_too_large` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `fx.invalid_amount` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `fx.invalid_pair` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `fx.no_quote` | 503 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `http.{status}` | - | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `idempotency.in_progress` | 409 | ledger, shared, transfers | `src/BuildingBlocks/Lab.Application/IdempotentCommandHandler.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/DurableIdempotency.cs`<br>`src/Services/Ledger/Lab.Ledger.Infrastructure/PostgresJournalStore.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs` |
| `idempotency.key_reuse` | 422 | accounts, ledger, shared, transfers | `src/BuildingBlocks/Lab.Application/IdempotentCommandHandler.cs`<br>`src/Services/Accounts/Lab.Accounts.Application/Handlers.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/DurableIdempotency.cs`<br>`src/Services/Ledger/Lab.Ledger.Domain/Journal.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransferOpsStore.cs` |
| `identity.confirmation_rate_limited` | 429 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.email_taken` | 409 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.hashing_saturated` | 503 | identity | `src/Services/Identity/Lab.Identity/HashingGate.cs` |
| `identity.invalid_confirmation_token` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_credentials` | 401 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_email` | 422 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_refresh_token` | 401 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_reset_token` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.locked` | 429 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.not_found` | 404 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.password_reset_rate_limited` | 429 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_already_enabled` | 409 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_invalid` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_not_started` | 422 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_required` | 401 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.unknown_tenant` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.weak_password` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `invoice.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Invoices.Host/InvoicesService.cs` |
| `kyc.empty` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/KycDocumentEndpoints.cs` |
| `kyc.idempotency_key_reused` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.invalid_file_name` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.not_found` | 404 | accounts | `src/Services/Accounts/Lab.Accounts.Api/KycDocumentEndpoints.cs` |
| `kyc.not_uploading` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.quota_exceeded` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.scan_gave_up` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.size_mismatch` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.too_large` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.unavailable` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.unsupported_content_type` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.unsupported_kind` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.upload_expired` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.upload_incomplete` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `ledger.amount_overflow` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.cell_copy_conflict` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.cell_saturated` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.forbidden` | 403 | ledger | `src/Services/Ledger/Lab.Ledger.Api/FundHoldEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs` |
| `ledger.insufficient_funds` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.invalid_account` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.invalid_currency` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.no_placement` | 403 | ledger | `src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.reference_required` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.reference_reused` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.tenant_migrating` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.tenant_moved` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.too_few_postings` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.unbalanced` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.zero_amount` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `money.invalid_format` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `money.out_of_range` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `money.too_many_decimals` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `money.unknown_currency` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `onboarding.beneficial_owners_required` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `onboarding.incomplete` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `onboarding.not_approved` | 422 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `onboarding.wrong_state` | 422 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `ops.already_resolved` | 409 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.concurrent_update` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs` |
| `ops.currency_invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `ops.needs_owner` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs` |
| `ops.not_found` | 404 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.owner_required` | 400 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.reason_required` | 400 | transfers | `src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.resolution_required` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs` |
| `ops.status_invalid` | 400 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `order.customer_email_required` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.empty` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.forbidden` | 403 | checkout | `src/Services/Checkout/Lab.Orders.Host/OrdersService.cs` |
| `order.invalid_customer_email` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.invalid_line` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Orders.Host/OrdersService.cs` |
| `payment.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Payments.Host/PaymentsService.cs` |
| `payout.amount_mismatch` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.bank_not_configured` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Application/PayoutHandlers.cs` |
| `payout.bank_outcome_unknown` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.bank_unavailable` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.conflicting_outcome` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.unknown_event_type` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.unknown_reference` | 404 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.wrong_bank` | 403 | ledger | `src/Services/Ledger/Lab.Ledger.Application/PayoutHandlers.cs` |
| `projection.behind` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `projection.not_found` | 404 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `projection.not_leader` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `queue_token_expired` | 410 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransferGate.cs` |
| `queue_token_invalid` | 403 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransferGate.cs` |
| `rate_limit_unavailable` | 503 | shared | `src/BuildingBlocks/Lab.Web/DistributedRateLimiting.cs` |
| `rate_limited` | 429 | shared, transfers | `src/BuildingBlocks/Lab.Web/RateLimiting.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `read.invalid_min_position` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Api/ReplicaReadEndpoints.cs` |
| `read.invalid_min_revision` | 400 | shared | `src/BuildingBlocks/Lab.Web/LabWebExtensions.cs` |
| `read.revision_not_written` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `receipt.not_found` | 404 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `request.body_too_large` | 413 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.headers_too_large` | 431 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.invalid` | 400 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.length_required` | 411 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.method_not_allowed` | 405 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.not_acceptable` | 406 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.unsupported_media_type` | 415 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `route.not_found` | 404 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `saga.not_parked` | 409 | shared | `src/BuildingBlocks/Lab.Sagas/SagaInstance.cs` |
| `saga.outcome_unknown` | 409 | shared | `src/BuildingBlocks/Lab.Sagas/SagaInstance.cs` |
| `saga.past_pivot` | 409 | shared | `src/BuildingBlocks/Lab.Sagas/SagaInstance.cs` |
| `saga.step.exception` | 500 | shared | `src/BuildingBlocks/Lab.Sagas/SagaOrchestrator.cs` |
| `saga.step.exhausted` | 500 | shared | `src/BuildingBlocks/Lab.Sagas/SagaOrchestrator.cs` |
| `search.invalid_limit` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/MerchantAutocomplete.cs`<br>`src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `search.invalid_offset` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `search.invalid_prefix` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/MerchantAutocomplete.cs` |
| `search.invalid_query` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `search.suggest_timeout` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/MerchantAutocomplete.cs` |
| `search.unavailable` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `server.error` | 500 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `server.unavailable` | 503 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `service_saturated` | 503 | shared, transfers | `src/BuildingBlocks/Lab.Web/WriteCapacity.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransferAdmission.cs` |
| `session.expired` | 401 | bff | `src/Services/Bff/Lab.Bff/SessionService.cs` |
| `session.not_revocable` | 422 | identity | `src/Services/Identity/Lab.Identity.Host/IdentityHost.cs` |
| `session.required` | 401 | bff | `src/Services/Bff/Lab.Bff/SessionService.cs` |
| `spending.invalid_month` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `stock.negative` | 400 | checkout | `src/Services/Checkout/Lab.Inventory.Host/InventoryService.cs` |
| `stock.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Inventory.Host/InventoryService.cs` |
| `store.outcome_unknown` | - | shared | `src/BuildingBlocks/Lab.SharedKernel/StoreOutcomeUnknownException.cs` |
| `store.unavailable` | - | shared | `src/BuildingBlocks/Lab.SharedKernel/StoreUnavailableException.cs` |
| `stream.too_many` | 429 | shared | `src/BuildingBlocks/Lab.Web/ServerSentEvents.cs` |
| `tenant.currency_not_allowed` | 422 | shared | `src/BuildingBlocks/Lab.Tenancy/TenantCatalog.cs` |
| `tenant.disabled` | 403 | shared | `src/BuildingBlocks/Lab.Tenancy/TenantCatalog.cs` |
| `tenant.forbidden` | 403 | agenttools | `src/Services/AgentTools/Lab.AgentTools.Api/Program.cs` |
| `tenant.not_found` | 404 | identity | `src/Services/Identity/Lab.Identity.Host/IdentityHost.cs` |
| `tenant.unknown` | 403 | shared | `src/BuildingBlocks/Lab.Tenancy/TenantCatalog.cs` |
| `tenant_quota_exceeded` | 429 | shared | `src/BuildingBlocks/Lab.Web/TenantQuota.cs` |
| `tenant_quota_unavailable` | 503 | shared | `src/BuildingBlocks/Lab.Web/TenantQuota.cs` |
| `transfer.forbidden` | 403 | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountDirectory.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `transfer.invalid` | 400 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `transfer.not_found` | 404 | transfers | `src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `transfer_queued` | 503 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransferGate.cs` |
| `webhook.bad_signature` | 401 | shared | `src/BuildingBlocks/Lab.Providers/Payments/PaymentPort.cs`<br>`src/BuildingBlocks/Lab.Providers/Verification/VerificationPort.cs` |
| `webhook.invalid_body` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Api/PayoutEndpoints.cs` |
| `webhook.invalid_signature` | 401 | ledger | `src/Services/Ledger/Lab.Ledger.Api/PayoutEndpoints.cs` |
| `webhook.malformed` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Payments/PaymentPort.cs`<br>`src/BuildingBlocks/Lab.Providers/Verification/VerificationPort.cs` |
| `webhook.not_configured` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/PayoutEndpoints.cs` |
| `webhook.unsupported_type` | 422 | shared | `src/BuildingBlocks/Lab.Providers/Payments/PaymentPort.cs` |
| `webhook.wrong_subject` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
<!-- error-catalog:end -->
