# Tenant analytics

Portuguese original: [../ANALYTICS-DO-TENANT.md](../ANALYTICS-DO-TENANT.md)

This page shows how a partner bank's admin sees, per week and per movement type, how many operations the bank had and what they added up to, always next to the same week a year earlier. It also walks through the system design reasoning behind it: why the numbers come from a dedicated read model instead of a query against the transactional store, what the lag and the rebuild cost you, and at what point you'd swap it for a data warehouse. The tests that prove each part, and what is still unproven, are at the end.

## Calling it

```http
GET /tenant-admin/analytics?from=2026-01-05&to=2026-03-29&currency=BRL
Authorization: Bearer <token with the admin role and a tenant claim>
```

`from` and `to` are dates, and each one widens to the ISO week it falls in, which runs Monday to Sunday in the tenant's time zone. That zone comes from the catalog and is echoed back in `timeZone`. Leave the dates out and you get the last 12 weeks up to today, where "today" is also the date on the tenant's wall clock; a single call covers at most 53 weeks. `currency` defaults to the tenant's currency in the catalog. Errors are a 400 with a stable code: `analytics.invalid_currency`, `analytics.invalid_range` (start after end) and `analytics.range_too_long`.

The response lists every week in the range and, in each week, every movement type, including the ones at zero. Each cell carries `count` and `totalMinor`, an integer in the currency's minor unit written as a JSON string (`"15025"`, for example), and `exponent` tells you how many decimals that unit has. You also get the prior year fields: `priorCount`, `priorTotalMinor`, `countDelta`, `totalDeltaMinor` and `totalChangeBasisPoints`. The three amount fields (`totalMinor`, `priorTotalMinor` and `totalDeltaMinor`) are strings, while counts and basis points are numbers; the "Totals past 2^53" section below explains why. You also get `totals`, the range summed per type, and `lastMovementAt`, the newest movement the projection has already counted for that tenant in that currency.

## Who can read it

Only an admin of the tenant itself, which means a token with the `admin` role and a `tenant` claim. The `lab-tenant-admin` policy (`RequireTenantAdmin` in `Lab.Auth`) answers 403 to a customer, an operator, a service token and also a platform admin with no tenant claim, because an aggregate with no tenant has no owner. The tenant always comes from the token. There is no tenant parameter, and a `?tenant=` in the URL is ignored, so an admin of tenant A never sees tenant B, not even through a bug in the route, since the SQL query filters on `tenant_id` too.

The route lives under `/tenant-admin` rather than `/admin` because of the authorization model. In the lab, `/admin/**` is the platform operator's surface, guarded by the `X-Admin-Key` header and checked by the contract audit (`scripts/audit-contracts.py`). Putting a per-tenant token route under that prefix would blur the line between the platform key and the role of someone who runs one bank.

## Movement types

The classification comes from the account events, in `AnalyticsClassifier`:

| Type | Event |
|---|---|
| `deposit` | `MoneyDeposited` or `AccountShardCredited` with no counterparty and no transfer reference |
| `transfer-in` | a deposit whose reference ends in `:credit` or that names a counterparty, which is how the transfer saga credits the destination |
| `transfer-reversal` | a deposit whose reference ends in `:refund`, which is the saga's compensation when the credit to the destination fails |
| `withdrawal` | `MoneyWithdrawn` |
| `card` | `CardPurchaseAuthorized` |
| `transfer-out` | `MoneyTransferred` |

A hot account sweep (`ShardSwept`) is left out, because it only moves into the primary balance money the shard credit already counted. Opening an account and turning on a hot account aren't movements either. Fees don't show up because the accounts domain has no fee event today; once one exists, it becomes a new row in this table. The transfers service events aren't read, since the debit and credit the saga causes already arrive as account events, and reading both sides would count the same transfer twice.

## The read model

Each row of `analytics_weeks` is one tenant, one currency, one time zone, one ISO week of that zone, one type and the projection that wrote it, with the count, the total as a `bigint` in minor units, and the time of the newest movement. The currency and the zone are both part of the primary key, so neither the projection nor the query can add reais to pounds, or mix a week cut in one zone with the same week cut in another. The event amount, a decimal in major units, is converted with `Money.FromMajor`, which is exact. An amount with more decimals than the currency allows, which only shows up in events written before accounts started checking amounts, is left out of the series, from both the count and the total, instead of being rounded into it, and the checkpoint still moves so the projection never stalls.

Two projections write to the same tables. `AccountAnalyticsProjection` subscribes to the `account` category and `ShardAnalyticsProjection` to `accountshard`, where a hot account's deposits land. Each one has its own checkpoint and tags its rows with its name, and the read sums both. That way, rebuilding one source deletes only what it wrote and leaves the other's rows alone.

Since each event adds 1 and an amount to a row that already exists, applying the same event again would count it twice. That's why the checkpoint moves in the same transaction as the increment, and the checkpoint makes the call. The transaction first tries to move it with `UPDATE ... WHERE position < @position`. If no row changes, the event was already counted, so the transaction rolls back without touching the totals. The same `UPDATE` also locks the checkpoint row, which means two replicas that happen to deliver the same event at once queue up and only the first one adds. The in-memory version (`InMemoryTenantAnalyticsStore`) follows the same rule, and it's the one the replay suite uses.

Until this version, weeks were cut in UTC and stored in `analytics_weekly`, with the checkpoint in `analytics_checkpoints`. Those tables stay where they are, but nothing reads them anymore. The new tables, `analytics_weeks` and `analytics_week_checkpoints`, start with no checkpoint, so the projection fills them from the first event on its first start after the change. If you want the space back, drop the old ones by hand.

`Analytics:ConnectionString` points the projection at Postgres. Without it, the same rows live in memory and get rebuilt from EventStoreDB every time the service starts, which works but throws the work away on each restart. The query also works against the in-memory store, unlike statement search, which needs Postgres to rank by relevance.

## The year over year comparison

The prior year is the same ISO week number in the previous ISO year. That compares Monday with Monday and keeps the same number of weekdays, which a calendar date comparison doesn't guarantee. There's one case with no match, though: week 53 of a year that follows a 52 week year, such as 2026-W53. There the prior fields come back `null`, and the console says "no comparable week".

The difference between `null` and zero is deliberate. A week that existed and had no movement comes back as zero, and a week that doesn't exist comes back as `null`, so nobody mistakes "nothing happened" for "can't compare". `totalChangeBasisPoints` is the change in basis points, truncated toward zero, and it's `null` when the prior total is zero, because a percentage of nothing isn't a number. The math runs on `Int128` internally, and a result outside plus or minus 2^53 - 1 also becomes `null`, instead of a wrapped number or a number JavaScript would round. A change that large is over 90 trillion percent, so the `null` hides nothing anyone would read. In the range totals, the prior year only sums the weeks that have a match.

## Weeks in the tenant's time zone

A bank closes its week on its own clock, not Greenwich's. So the projection takes the instant of each movement, converts it to local time in the tenant's zone, and only then picks the ISO week. Weeks used to be cut in UTC, which meant a deposit at 22:30 on a Sunday in São Paulo, which is 01:30 on Monday in UTC, landed in the following week. With the zone, it stays on the Sunday it happened.

Daylight saving doesn't need a special case, because converting an instant to local time is never ambiguous. The hour the clock repeats when daylight saving ends shows up twice on the wall clock, but each instant maps to exactly one of the two, and both fall on the same Sunday. The hour the clock skips when it starts simply gets no instants at all. The visible effect is that the week crossing the change lasts 167 or 169 hours instead of 168. The trickiest case is daylight saving that starts at midnight, as Brazil did until 2019: on November 4, 2018, the São Paulo clock jumped from 23:59 on Saturday straight to 01:00 on Sunday, and the boundary of the following week is still local midnight on Monday, which existed as usual.

The zone is read from the catalog when the event is applied, and each row keeps the zone it was cut in. That has a consequence worth spelling out: changing a tenant's zone means rebuilding the projection (`POST /admin/projections/accounts-tenant-analytics/rebuild`, and the same for `accounts-tenant-analytics-shards`). Until someone does, the query reads only the rows of the current zone, so the old weeks show up empty rather than mixed with the new zone's. A missing number is visible; a number that adds up two different calendars would slip by unnoticed. In memory, which is how Compose and the demo run, the projection is rebuilt on every start and the problem never shows, since changing the catalog means restarting the service anyway.

The catalog, for its part, refuses to load a zone the host doesn't know, so a typo stops the service at startup instead of turning into a wrong calendar. The ids are IANA, and the .NET `aspnet` image, which is Debian based, ships the `tzdata` database that resolves them.

## Totals past 2^53

The minor unit total is the sum of every movement of one type in one week, and nothing keeps that sum below a `long`'s ceiling. A JSON reader that stores numbers as doubles, which is what JavaScript does, only holds integers exactly up to 2^53 - 1 (9,007,199,254,740,991). Past that, 9,007,199,254,740,993 quietly becomes 9,007,199,254,740,992. In reais the ceiling works out to about 90 trillion, far beyond what a partner bank moves in a week, but it's a bound the code doesn't enforce, and it shifts with the currency: in yen, which has no decimals, every unit counts.

That's why the three amount fields travel as strings holding a base 10 integer, and the reader decides how to interpret them. The console never runs that string through a JavaScript `number` for anything it prints: it places the decimal point on the string itself according to `exponent`, hands the decimal to `Intl.NumberFormat`, which formats strings exactly, and works out the change in `BigInt`. Only the bar heights go through a `number`, because being off by a pixel doesn't change what you read.

Counts stay numbers, and there the bound is proven by arithmetic rather than by a test: to pass 2^53 in one week, a tenant would need around 15 billion movements per second for the entire week. Basis points stay numbers too, because the rule above already returns `null` outside the safe range.

## Why a separate read model instead of querying the transactional store

"How much did each bank move per week" is a BI question, and its shape is different from the shape of the transactional data. The write side stores events per account, ordered by revision and tuned for loading one aggregate and deciding one operation. Answering the dashboard from there would mean reading every stream of every account in the tenant, folding the events and grouping by week on every click. Even in a relational database, a `GROUP BY` over the postings table competes for the same indexes, the same cache and the same locks that debits and credits use, so the dashboard someone opens on Monday morning ends up fighting the customer who's trying to pay a bill.

Splitting off the analytical read is exactly what CQRS buys you here. The projection does the work once per event, when it happens, and writes it in the shape of the question: one row per tenant, currency, week and type. The query then reads at most 53 weeks times six types, twice (this year and last), no matter how many movements there were. It's a short scan on the `(tenant_id, currency, time_zone, week_start)` index that never touches the write path.

That comes at a price in two parts, and both need saying.

The first is lag. The number on screen is only as fresh as the last event the projection applied. For a weekly dashboard, seconds of lag don't change any decision, which is why the operation is PA/EL in the consistency table, but the lag has to be visible, and that's what `lastMovementAt` is for. The console shows that time and says the number comes from a projection. If the projection stops, the dashboard freezes at the last counted value, and today nothing alerts on it, since projection lag has no target or alert in the lab.

The second is the rebuild cost. Changing the classification, say splitting fees out once they exist, means rebuilding the projection from event zero (`POST /admin/projections/accounts-tenant-analytics/rebuild`). That's cheap in a lab and expensive in a bank with years of events, because the time grows with the whole history rather than with the size of the dashboard. While it rebuilds, the table starts empty and fills up, so the dashboard shows partial numbers. A more mature approach rebuilds into a new table and swaps names once it catches up, blue-green style, which the lab doesn't do yet.

## When to move to a data warehouse

The read model works while the questions are few, known up front and fit a small table per tenant. It stops working in three situations. The first is when the questions open up: slicing by merchant, by amount band, by customer cohort, by hour of day. Every new slice becomes a new projection and a new rebuild, and at that point a columnar store that takes arbitrary SQL (BigQuery, Snowflake, Redshift, ClickHouse) beats one table per question. The second is when the data has to cross sources, joining accounts, the ledger, checkout and external data, which calls for a dimensional model (facts and dimensions) in one place. The third is when volume and retention outgrow what an operational Postgres holds comfortably, or when the data team needs historical reprocessing without touching production.

At that point the same event stream stays the source. The natural path is to feed the integration events (which the lab already ships to Kafka through the outbox) into a pipeline that writes columnar files partitioned by date, and let the warehouse do what this read model does, minus the fixed shape. The small read model can keep serving the console screen, which needs low latency and a stable answer, while the warehouse handles exploration.

## The console

The screen lives at `#/analytics` and shows up in the menu, under "Administration", only for someone with the `admin` role and a tenant claim (`isTenantAdmin`). Anyone else who opens the route sees a notice, and the console doesn't even call the API. The chart groups bars by week: the filled bar is this year and the outlined bar is last year, and a week with no match draws no prior year bar. You pick the movement type and the measure (amount or count) with segmented buttons. Below the chart, a real table carries the same numbers with the change, for screen readers and for anyone who wants the exact value, and that value is printed from the string without rounding. A line says which time zone cuts the weeks, and the time of the last movement is shown on that zone's clock. Colors and contrast come from the console tokens, so the screen follows both the light and the dark theme, and the copy exists in pt-BR and English.

## The tests

- `tests/Unit/Lab.Accounts.Tests/TenantAnalyticsTests.cs` checks the series against a fixture added up by hand (two tenants, two currencies, a year earlier and every type), the prior year math with an empty week, a zero prior total and a week 53 with no match, basis point truncation, keeping currencies and tenants apart, a redelivered event counted once, rebuilding one source without erasing the other, and parameter validation.
- `tests/Unit/Lab.Accounts.Tests/TenantAnalyticsTimeZoneTests.cs` uses UTC instants written next to the local time they stand for to check the week of a Sunday night in São Paulo, a Monday morning in Auckland and the turn into 2026-W53, the week boundaries across the New York and London clock changes, London's repeated hour and Brazil's 2018 daylight saving, which started at midnight. It also checks that those weeks last 167 or 169 hours, that "today" is the date on the tenant's wall clock, and that rows cut in an older zone don't mix with the current one until a rebuild cuts them again.
- `tests/Unit/Lab.BuildingBlocks.Tests/TenancyTests.cs` checks that each tenant resolves its own zone, that an unknown tenant falls back to the platform's, and that an unknown or blank zone stops the catalog from loading.
- `tests/Unit/Lab.Replay.Tests/ReplayTests.cs` runs the recorded corpus through both projections and compares the result with `golden/accounts-tenant-analytics.json`. The same test checks the count against the journal and the incoming total against the journal plus the shard credits. Another test reapplies every event and then rebuilds from scratch, and the rows come out identical.
- `tests/Integration/Lab.Accounts.IntegrationTests/TenantAnalyticsTimeZoneTests.cs` calls the route with a pre-filled in-memory store and reads the raw JSON: a total of 9,007,199,254,740,993 comes back as the exact string, so does the difference, out of range basis points come back `null`, `timeZone` carries the tenant's zone, and rows from another zone are left out. Against a real Postgres, the same file checks that the store keeps zones apart and sums past 2^53 without losing anything.
- `tests/Integration/Lab.Accounts.IntegrationTests/TenantAnalyticsTests.cs` runs against a real Postgres, with a database per test: minor unit totals through the route, isolation between tenants, the tenant coming only from the token, 401 and 403 for every role that isn't a tenant admin, the coded 400s, a rebuild through the admin route giving back the same series, and the Postgres store counting a repeated position once and keeping currencies apart.
- `clients/web/src/features/analytics/analytics.test.tsx` checks who counts as a tenant admin, reading minor units with the exponent, placing the decimal point on the string without going through a `number`, the change worked out in `BigInt`, a total past 2^53 printed down to the last cent, the line that names the zone, the difference between `null` and zero, switching type and measure, the copy in pt-BR and English, and the error state.
- The TypeScript client smoke calls the route with a tenant admin token against the running stack, checks that the amounts are integer strings and that the zone comes back, and checks that a customer gets 403.

## What isn't proven yet

- Nothing has been measured for latency, volume or projection lag. There's no target or alert for the lag.
- In Compose and on the demo, `Analytics:ConnectionString` isn't set, so the projection runs in memory and is rebuilt every time the service starts. Only the integration tests exercise the Postgres path.
- The time zone tests depend on the `tzdata` database of the machine running them. When a country changes its daylight saving rules, a newer database can cut weeks already stored differently, and nothing detects that or rebuilds the projection on its own.
- Changing a tenant's zone triggers no rebuild and no alert. Until someone rebuilds, the old weeks show up empty on Postgres.
- Moving from `analytics_weekly` to `analytics_weeks` in a database that already had the old tables hasn't been tested; the integration tests always start from an empty database.
- Keeping counts below 2^53 is an order of magnitude argument, not a check in the code.
- The console formats the exact value by passing a string to `Intl.NumberFormat`, which current browsers accept, but that has only been tested in the Node runtime behind Vitest, not in a browser.
- The console has no period or currency picker: it shows the default 12 weeks in the tenant's currency.
- There's no browser end to end test for this screen; the console's proof is its unit tests.
- A legacy movement left out for being finer than its currency isn't reported anywhere, so a series that skipped one looks the same as one that didn't.
