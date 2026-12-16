---
title: Accounts
lead: Customer accounts kept as event streams, where the balance is the sum of the events.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/CACHE-QUENTE.md
  - docs/en/CACHE-STAMPEDE.md
  - docs/en/STATEMENT-EXPORT.md
  - docs/en/STATEMENT-SEARCH.md
  - docs/en/TENANT-ANALYTICS.md
  - docs/en/KYC-UPLOAD.md
  - docs/CONTA-QUENTE.md
  - docs/en/HOT-ACCOUNT.md
  - docs-site/openapi-examples/accounts.json
  - src/Services/Accounts
  - docs/GATEWAY.md
  - docs/en/LEADER-ELECTION.md
---
## Fundamentals

An account is an aggregate stored as a stream in EventStoreDB. The aggregate makes the decision, and the append succeeds only if the stream is still at the revision the aggregate read, so a concurrent writer gets a conflict and retries.

Reads never touch the stream. Instead, a subscription builds a MongoDB read model with a hot cache in front of it. When many requests miss that cache for the same account at once, each instance reads MongoDB once and shares the result, and cache entries live 5 seconds give or take 20%, so entries written together don't all expire in the same instant. Every write returns the stream `version` it reached, and if you send that number in `X-Min-Revision` when you read the balance or the statement, the read waits up to a second for the projection to catch up. If it doesn't, you get a 409 `projection.behind` with `Retry-After`, never a stale response.

A merchant account that takes hundreds of credits at once can be turned hot. Its credits then land on one of K sub-balance streams, picked by hashing the `reference` or the `Idempotency-Key` so a retry always reaches the same shard, and a sweep moves that money into the account's own stream in a single append with an exactly-once effect. Debits still spend only the account's own stream, which sweeps first when it runs short, so it is never overdrawn. The balance you read is the account plus whatever the shards hold that hasn't been swept yet. No account is hot unless operations list it in `HotAccounts:Accounts`, and once turned on, the flag lives in the stream.

The account currency has to be its tenant's currency and a supported ISO 4217 code, and every amount has to be exact in that currency, which means a fraction of a cent or a decimal in yen is rejected before any event is written.

## Implementation guide

Open an account and then deposit into it. Writes need an `Idempotency-Key` header, and every unsafe call through the gateway also needs `X-Lab-Csrf: 1`. Repeating a deposit, withdrawal, card purchase or transfer leg with the same key applies it once, with or without a `reference`, even when the replica that took the first attempt died after writing the event. If that happened, the key returns 409 `idempotency.in_progress` until its 30-second reservation runs out, and the `Retry-After` header tells you how long that is, so retry with the same key once it passes. Opening an account follows the same rule: its id comes from your tenant, the customer and the key, so a retry returns the account the first attempt opened. Keys belong to your tenant and to the caller that sent them, which means another tenant or another customer using the same key never gets your result and never blocks your write. A stored result keeps being returned for 30 days, after which a TTL index in Mongo removes it.

@example accounts openAccount

@example accounts deposit

@operations

## Events

The stream holds `AccountOpened`, `MoneyDeposited`, `MoneyWithdrawn`, `MoneyTransferred` and `CardPurchaseAuthorized`, plus `HotAccountEnabled` and `ShardSwept` on a hot account, whose shard streams hold `AccountShardOpened` and `AccountShardCredited`. `AccountOpened` carries the tenant, and older events without that field are still readable, so the change did not need a version bump.

Every event that moves money stores the amount as a whole number of the currency's minor unit (`amountMinor`) next to the `currency`, so 10.50 BRL is stored as `1050`. Events written before that change kept a decimal amount and no currency, and they stay in the store as they are: on every read an upcaster takes the currency from the stream's opening event and converts the amount exactly. If a stored amount has more decimals than the currency allows, the read stops with an error instead of rounding it. The API and the integration events still show amounts in major units, so nothing changes on your side.

Projections consume the stream to build the read model and the account journal, and you can delete either one and rebuild it by replay.

If you integrate with a tenant, `GET /v1/events` pages through every event of your tenant, oldest first, so you can recover deliveries you missed. Each item is the envelope Accounts publishes to Kafka plus a cursor; send `next` back as `after`, and drop duplicates by `eventId`, because delivery is at least once. Only a service token bound to the tenant, or staff of that tenant, can read it.

To get a statement as a file, send `POST /accounts/{id}/statement-exports` with an `Idempotency-Key`, a `from` and `to` range and `format: csv`. You get a 202 right away, and a worker builds the CSV in the background and stores it in an S3-compatible bucket. Poll `GET /statement-exports/{exportId}` until it says `ready`, then download from `downloadUrl`, a pre-signed URL that lives for 5 minutes; read the job again whenever you need a fresh one. Amounts carry exactly the currency's decimals, any text cell a spreadsheet would read as a formula starts with an apostrophe, and the bucket deletes the file after 7 days.

To upload a KYC document, send `POST /kyc-documents` with an `Idempotency-Key`, the `holderId`, the `kind`, the file name, the content type and the exact `sizeBytes`. You get a 201 with one pre-signed `PUT` URL per 5 MiB part, with the part's size signed into the URL so the bucket rejects a body of any other size, and you send each part straight to an S3-compatible bucket, so the bytes never pass through the service and its credentials never reach you. If the connection drops, `GET /kyc-documents/{id}/upload` lists the parts the bucket already holds and signs fresh URLs only for the missing ones. When nothing is missing, `POST /kyc-documents/{id}/complete` joins the parts and returns 202, and a worker then moves the document through `pending` and `scanning` to `verified` or `rejected`. Only a verified document carries a `downloadUrl`, which lives for 60 seconds, and the file of a rejected document is deleted from the bucket. The scan in this lab is a stand-in that checks the file's leading bytes against its type and flags the EICAR test signature, so it proves the state machine and its fail-closed retries, not real malware detection.

To find a line, send `GET /accounts/{id}/statement/search?q=...`. The search runs on Postgres full text in your tenant's language, so `farmacias` finds "farmácia" for a Portuguese tenant and `run` finds "running" for an English one, and a match in the merchant ranks above the same word in the reference. Page with `limit` (up to 50) and `offset` (up to 1000) and follow `nextOffset` until it is null. When no word matches, a trigram fallback still finds a misspelled merchant and `match` comes back as `fuzzy`. The index is its own projection, fed by the same events as the statement, so it can be rebuilt by replay, and like the statement it is eventually consistent. To suggest merchants while the customer types, send `GET /accounts/{id}/statement/merchants?prefix=...`: names that start with the prefix come first, the most used ones on top, and from 3 characters on a trigram match fills the rest of the list, so a typo still finds the merchant. The suggestions cover the whole history of the account, including lines that were indexed before the route existed.

If you administer a tenant, `GET /tenant-admin/analytics` returns, per ISO week, how many movements of each type happened and what they added up to in the currency's minor units, next to the same week a year earlier and the difference between the two. Weeks run Monday to Sunday on the bank's own clock, in the time zone the tenant catalog gives it, which the response names in `timeZone`, so a Sunday night movement in São Paulo stays in that week. The amounts come back as strings holding an integer, so a JavaScript client never rounds a total past 2^53. The tenant always comes from the token, and only the admin role can read it; a customer token gets 403. Each currency is its own series, picked with `currency`, and the default is the last 12 weeks, with at most 53. The numbers come from their own Postgres projection, fed by account and shard events and rebuildable by replay, so they are eventually consistent like the statement, and `lastMovementAt` tells you how far it has caught up.

## Errors and troubleshooting

Business rejections use stable codes: `account.not_found`, `account.forbidden`, `account.insufficient_funds`, `account.invalid_amount`, `account.currency_not_allowed`, `account.invalid_currency`, `account.currency_mismatch` (a transfer between two currencies) and `account.same_account`. Opening an account with a token from an unknown or disabled tenant gets 403 `tenant.unknown` or `tenant.disabled`. The amount checks shared with the ledger use `money.too_many_decimals` and `money.out_of_range`. On the event feed, a customer token gets 403 `events.forbidden`, and a malformed cursor, or one issued to another tenant, gets 400 `events.invalid_cursor`. A statement export over 10,000 lines gets 422 `export.too_many_rows`, any format other than `csv` gets 400 `export.unsupported_format`, and the same `Idempotency-Key` with another range gets 409 `export.idempotency_key_reused`. Where no object store is configured, as on the public demo, both export routes return 503 `export.unavailable`. Search returns 400 `search.invalid_query`, `search.invalid_limit` or `search.invalid_offset` for inputs out of range, and 503 `search.unavailable` where no search database is configured. Merchant suggestions return 400 `search.invalid_prefix` or `search.invalid_limit`, and 503 `search.suggest_timeout` when the query runs past its database time budget, which is not the same as finding nothing. The public demo runs search on the same Postgres as transfers. Analytics returns 400 `analytics.invalid_currency`, `analytics.invalid_range` or `analytics.range_too_long`. A KYC upload above 20 MiB gets 400 `kyc.too_large`, a type other than PDF, JPEG or PNG gets 400 `kyc.unsupported_content_type`, a customer over 10 documents or 100 MiB gets 422 `kyc.quota_exceeded`, completing with a part missing gets 409 `kyc.upload_incomplete`, and an upload left open for 24 hours is aborted and turns `expired`. Where no object store is configured, as on the public demo, the KYC routes return 503 `kyc.unavailable`.

Asking for another tenant's account returns `account.not_found`, the same response as for an account that doesn't exist. Exports, search and KYC documents go one step further: another customer's account, someone else's export and someone else's document all return 404, so a guessed id confirms nothing. Every 429 carries `Retry-After`, and its title tells you who hit the limit: `rate_limited` when this caller went over its own limit, `tenant_quota_exceeded` when the whole tenant spent its shared write quota. A 503 `service_saturated` means every write slot stayed busy for a full second. A 503 `store.outcome_unknown`, on the other hand, means the event store didn't confirm the write in time, so it may or may not have gone through: repeat the same request with the same `Idempotency-Key` after `Retry-After`. On deposits, withdrawals and card purchases the repeat finds out what happened and returns the result without applying the effect twice. Never switch keys here, because a new key is a different operation. A 503 `store.unavailable` means the event store didn't respond to a read in time, so the request stopped before it finished, and you simply try again after `Retry-After`. In the local stack the per-caller limit lives in Redis and holds across replicas; with Redis down, creating a statement export returns 503 `rate_limit_unavailable` without doing anything, and every other route falls back to the replica's own limit.

## Scope and limits

Tenants are isolated in the application and in the read model, but there is no stream per tenant. On a hot account, the statement, the journal and the live stream show each sweep rather than each credit, and there is no endpoint to turn an account hot. When a projection has not caught up yet, reconciliation reports it as lagging rather than as an error.

Every replica serves `/health/ready`, which turns 503 as soon as shutdown starts, and drains before it stops: it keeps serving for `Shutdown:DrainSeconds`, then ends open event streams with an `end` event whose reason is `draining`, so the client reconnects with `Last-Event-ID`. Each replica also reports how many event streams it holds open, by tenant, in `lab.sse.open_streams`, and how long a live event takes to reach the wire in `lab.sse.delivery_latency`. In the local stack, a second replica can run behind the YARP gateway with `Projections:Run=false`, so projections run on one replica only. Point `Leadership:ConnectionString` at a Postgres and the replicas elect a leader through a lease for the projections, the hot account sweep and the export worker, and every checkpoint write carries a fencing token that only ever increases, so a former leader that wakes up after a pause gets its write rejected. Tests prove failover and the rejection with two candidates in one process; the local stack and the public demo don't enable election yet, and the demo runs a single replica.
