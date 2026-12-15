# Asynchronous statement export

Portuguese original: [../EXPORTACAO-EXTRATO.md](../EXPORTACAO-EXTRATO.md)

This page shows you how to ask for an account statement as a CSV file, follow the request until the file is ready, and download it from a URL that expires on its own. It also explains why the work runs outside the request, how it survives a restart, and what is still unproven.

## Asking for an export

Send `POST /accounts/{id}/statement-exports` with an `Idempotency-Key` and a body with the range and the format:

```json
{ "from": "2026-11-01T00:00:00Z", "to": "2026-12-01T00:00:00Z", "format": "csv" }
```

You get a 202 with `Location: /statement-exports/{exportId}` and the job in the body. From then on you poll `GET /statement-exports/{exportId}`, which returns the status and, once the file is ready, a pre-signed URL that downloads straight from the object store without going through the service.

The range is half open, so it includes lines at or after `from` and before `to`. If `to` is in the future, the end is cut at the moment of the request, which means a retried job writes exactly the same lines. The only format is `csv`; `pdf` or anything else gets 400 `export.unsupported_format`.

Sending the same request with the same key returns the same job with the same id. Reusing the key with another range or format is a 409 `export.idempotency_key_reused`, because the key already answered for a different request.

## Statuses

| Status | Meaning |
|---|---|
| `pending` | Stored and waiting for a worker. A job handed back to wait for the projection, or after a failure, is pending too |
| `running` | A worker took the job and holds a lease on it |
| `ready` | The file is in the bucket. The response carries `downloadUrl`, `downloadExpiresAt`, `rows`, `bytes` and `expiresAt` |
| `failed` | It won't run again. `error.code` tells you why: `export.too_many_rows`, `export.too_large`, `export.projection_behind` or `export.gave_up` |
| `expired` | The retention is over. The bucket has deleted the file or soon will, and the response has no URL |

## Why it runs outside the request, and how the job survives

Building a long statement and writing it to an external store can take longer than a request should hold, and the store might be down at that very moment. So the request only stores the job and answers, and a worker does the rest.

The job lands in the Mongo collection `statement_exports` before the response goes out, with a unique index on `(TenantId, AccountId, IdempotencyKey)`. That index is what lets a repeated request find the existing job instead of creating another one. The worker runs in every Accounts replica, or only in the one holding the `accounts/statement-exports` lease when leader election is on ([LEADER-ELECTION.md](LEADER-ELECTION.md)), and takes work with a single `FindOneAndUpdate`, which picks the oldest job that is `pending`, or `running` with an expired lease, marks it `running`, renews the lease and counts the attempt. While a lease is valid, two workers never hold the same job.

Every step is safe to run twice, because:

- the object key is fixed by the job id (`statement-exports/{tenant}/{account}/{exportId}.csv`), so writing again replaces the file, including a partial one left by a worker that died halfway;
- the end of the range was fixed when the job was created, so a retry reads the same lines;
- marking a job `ready` only applies to a job that isn't `ready` yet.

When a worker dies while holding a job, the lease runs out (2 minutes by default) and the next worker takes the job again, with the attempt counted. A failing object store hands the job back to `pending` with a growing delay, and after the fifth attempt the job is `failed` with `export.gave_up`.

The request also records the account version it read from the stream. The worker only builds the file once the statement projection has reached that version; until then it hands the job back without spending an attempt and tries again half a second later. If the projection hasn't caught up within 5 minutes, the job is `failed` with `export.projection_behind`. In other words, the file always includes the write the customer made right before asking.

## The file

The CSV follows RFC 4180, with CRLF line endings and UTF-8 without a BOM. The columns are `occurred_at`, `entry_id`, `kind`, `event_type`, `reference`, `merchant`, `counterparty_account_id`, `amount`, `balance_after` and `currency`. `entry_id` is the same stable id the statement and the journal use, and `balance_after` is the balance after that line, counting the lines before the range as well.

Amounts go through the `Money` value object (see [MONEY.md](MONEY.md)), so they carry exactly the currency's decimals: `100.00` in BRL, `1500` in JPY, `1.500` in KWD. An amount with more decimals than the currency allows is refused, never rounded.

References and merchants come from whoever made the payment, so text like `=HYPERLINK(...)` would turn into a formula when someone opens the file in a spreadsheet. Any text cell that starts with `=`, `+`, `-`, `@`, a tab, CR, LF or the full-width form of one of the first four signs gets a leading apostrophe, and a cell holding a comma, a quote or a line break is wrapped in quotes with the inner quotes doubled. The service writes the amounts itself and never copies them from the request, so a `-25.50` stays a number.

## Limits

| Limit | Default | Setting | When you go over |
|---|---|---|---|
| Lines per file | 10,000 | `Exports:MaxRows` | 422 `export.too_many_rows` on the request, or `failed` with the same code if the worker counts more |
| File size | 5 MiB | `Exports:MaxBytes` | `failed` with `export.too_large` |
| Range | 366 days | `Exports:MaxRangeDays` | 400 `export.range_too_long` |
| URL life | 300 s | `Exports:UrlTtlSeconds` | the URL stops working; call `GET` again |
| Retention | 7 days | `Exports:RetentionDays` | the job reads as `expired` and the bucket deletes the object |

The line limit is checked on the request already, against the statement read at the account's current version with the read-your-writes wait ([CACHE-QUENTE.md](../CACHE-QUENTE.md)), so a customer who just wrote gets the refusal right away. The worker checks again, because that wait has a ceiling and can end before the projection catches up. The file is built in memory, which is why the 5 MiB cap exists.

## Who sees what

The request and the status read follow the account's own scope: the token's tenant must be the account's tenant, and the caller must be the holder, staff of that tenant, or a service. Unlike the other account routes, which answer 403 for another customer's account, here another customer's account and another tenant's account both get 404 `aggregate.not_found`, and someone else's job gets 404 `export.not_found`. That way a guessed id doesn't even confirm that it exists.

## Pre-signed URL and retention

The service signs the URL with SigV4 locally, without calling the store, and the URL lives for `Exports:UrlTtlSeconds`, never past the end of the retention. Every `GET` of the job signs a fresh URL. The download comes with `Content-Disposition: attachment` and a name like `statement-{account}-{from}-{to}.csv`.

The signature covers the host, so the service has two addresses: `ObjectStore:Endpoint`, where it writes (`http://minio:9000` inside Compose), and `ObjectStore:PublicEndpoint`, where the customer downloads from (`http://localhost:9000` on your machine).

The first time the worker starts, it creates the bucket if it's missing and writes a lifecycle rule, `expire-statement-exports`, that expires everything under `statement-exports/` after `Exports:RetentionDays` days. The store does the deleting, not the service. On the API side, a job reads as `expired` once the retention ends even if the object is still there, since MinIO and S3 sweep lifecycle rules in batches rather than to the second.

## Configuration

| Compose variable | Setting | What it does |
|---|---|---|
| `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD` | `ObjectStore:AccessKey`, `ObjectStore:SecretKey` | MinIO credentials. `.env.example` ships local placeholder values, like the Postgres ones; anywhere else, set your own |
| `EXPORTS_PUBLIC_ENDPOINT` | `ObjectStore:PublicEndpoint` | Host of the pre-signed URL |
| `EXPORTS_BUCKET` | `ObjectStore:Bucket` | Bucket, `lab-statement-exports` by default |
| `EXPORTS_RETENTION_DAYS`, `EXPORTS_URL_TTL_SECONDS`, `EXPORTS_MAX_ROWS` | `Exports:*` | The limits above |

Without `ObjectStore:Endpoint` both routes answer 503 `export.unavailable` and the worker doesn't start. Without Mongo, jobs live in memory and don't survive a restart.

## How it was proven

- `tests/Unit/Lab.Accounts.Tests/StatementExportTests.cs` has 30 cases. `StatementCsvTests` covers the header, amounts and balance with the BRL, JPY and KWD exponents, the half-open range with the balance of earlier lines, the refusal of an amount that is too fine, and 15 cell cases (formulas with `=`, `+`, `-`, `@`, tab, CR and full width, quotes, commas, line breaks and plain text). `StatementExportTests` covers idempotency and the key conflict, the request refusals, a dead worker's lease, a lagging projection that doesn't spend an attempt, giving up after the last attempt, the byte cap, the worker's recount that refuses a range that grew past the line limit, and the `expired` status with a URL that never outlives the retention.
- `tests/Integration/Lab.Accounts.IntegrationTests/StatementExportTests.cs` has 5 tests against real EventStoreDB, Mongo and MinIO, each with its own database, bucket and tenants:
  - the whole flow, from the 202 to the download through the URL, with the content checked line by line (neutralised formula, quoted comma, `-25.50` and `124.45`), the repeated key and the 409 for a reused key, plus the lifecycle rule read back from the bucket;
  - a URL with a 2 s life, which downloads right away, gets a 403 from MinIO after 4 s and is replaced by a new one on the next `GET`;
  - the restart: a host without a worker accepts two jobs, one of them is taken the way a worker that dies halfway would take it, leaving half a file in the bucket, the host is thrown away, and the next host finishes both, the pending one in 1 attempt and the abandoned one in 2, with the full CSV in each;
  - isolation: another customer in the same tenant and a customer of another tenant both get 404 on the request and on the status read;
  - the line limit (422, with the projection caught up before the request), the `pdf` format (400) and a missing `Idempotency-Key` (400).
- The typed client smoke (`clients/typescript/src/smoke.ts`) calls both routes against the Compose services and downloads the CSV through the URL.

## What is not proven

- Nobody has watched MinIO delete a file. The test checks that the lifecycle rule is on the bucket, not that expiry happens, because it counts in days.
- Two replicas competing for the same queue at the same time were not tested. The handover was proven in sequence, with the lease expired, and the one-owner-at-a-time guarantee comes from `FindOneAndUpdate`, not from a race test.
- Volume was not measured. The tests use a handful of lines, and the 10,000-line and 5 MiB caps are a choice, not a measurement.
- The public demo on the VPS and the Kubernetes manifests have no object store, so both routes answer 503 there. The web console has no export button either.
- There's no PDF, no server-side encryption configured on the bucket, and every tenant shares one bucket, separated only by the key prefix.
- The MinIO in Compose is the `bitnamilegacy/minio` image, frozen at a 2025 release, because the official image is no longer published on Docker Hub. It's fine for the lab, not for production.
