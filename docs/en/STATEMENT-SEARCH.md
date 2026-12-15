# Statement search

Portuguese original: [../BUSCA-NO-EXTRATO.md](../BUSCA-NO-EXTRATO.md)

This page shows you how to search the text of an account statement, how to suggest merchants while the customer types, why the search lives in Postgres while the statement stays in Mongo, and which indexes carry each query. It also covers when moving search to a dedicated engine fed by CDC would pay off and what that move costs. It ends with the tests that prove each part and what is still unproven.

## Searching

```http
GET /accounts/{id}/statement/search?q=padaria&limit=20&offset=0
```

You get the matching lines best first and, on a tie, newest first. Each item carries the same stable id as the statement and the journal (`{account}:{revision}`), the kind, the signed amount, the reference, the merchant and a `rank`. The `match` field tells you how the result was found: `fulltext` when the words matched, `fuzzy` when only the trigram fallback found something, and `none` when nothing did.

You page with `limit` (1 to 50, default 20) and `offset` (0 to 1000). The order is total, because the revision breaks every tie, so pages never repeat or skip a line as long as the account gets no new entries. `nextOffset` is null on the last page. `q` must have 1 to 100 characters; outside that, or with `limit` or `offset` out of range, you get a 400 with `search.invalid_query`, `search.invalid_limit` or `search.invalid_offset`.

Isolation works like the statement export: another tenant's account and another customer's account both answer 404 `aggregate.not_found`, exactly like an account that does not exist, so a guessed id confirms nothing. The owner and the tenant come from the account stream (`IAccountLedger`), and the SQL query filters on `tenant_id` and `account_id` as well, which means even a bug in the route could not surface another tenant's line.

## Where search lives

The statement lives in Mongo, inside `AccountReadModel`, as an array of lines per account. That works well for showing the whole statement, but not for ranked text search that understands language and accents. So instead of moving the statement's source of truth, the lab adds a new projection, `accounts-statement-search` (`StatementSearchProjection`), that subscribes to the same `account` events and writes one row per entry into a Postgres table. Mongo remains the source of the statement; Postgres only holds a derived index.

Both projections turn an event into a line with the same function (`StatementLines.Of`), so the statement and the search can never disagree on what a line says. The table key is `(tenant_id, account_id, revision)` and inserts skip rows that already exist. Replaying an event, or rebuilding the projection from scratch by replay (`POST /admin/projections/accounts-statement-search/rebuild`), therefore writes the same rows, with the row and the checkpoint committed in one transaction.

`Search:ConnectionString` turns the projection on. Without it the projection keeps its rows in memory, which keeps the replay suite able to check them, and the route answers 503 `search.unavailable` instead of pretending nothing matched. The schema is created on first use, under an advisory lock, and again after a failed attempt.

## The search document

The `document` column is a `tsvector` that Postgres generates from the row itself:

```sql
document tsvector GENERATED ALWAYS AS (
    setweight(to_tsvector(config, coalesce(merchant, '')), 'A') ||
    setweight(to_tsvector(config, coalesce(reference, '')), 'B')) STORED
```

The merchant gets weight A and the reference weight B. With the default `ts_rank_cd` weights, a word in the merchant counts for more than the same word in the description, which is why "Padaria Estrela" ranks above "reembolso da padaria" when you search for "padaria". Transfers do keep the destination account as the counterparty, but that is an id rather than a name, so today only the merchant fills weight A.

## Language per tenant

Each row stores the text search configuration it was indexed with, chosen from the tenant's locale in `TenantCatalog` when the account opens:

| Tenant locale | Configuration | What it does |
|---|---|---|
| `pt-*` | `lab_portuguese` | Strips accents with `unaccent` and stems with the Portuguese stemmer |
| `en-*` | `lab_english` | Strips accents and stems with the English stemmer |
| anything else | `lab_simple` | Only strips accents and folds case, because a stemmer for the wrong language hurts more than it helps |

All three are copies of the built-in Postgres configurations with the `unaccent` dictionary in front of the stemmer. That is how `farmacias` finds "farmácia", `cafe sao joao` finds "Café São João" and, for an English tenant, `run shoe` finds "running shoes". The catalog always resolves a locale because the platform baseline is `pt-BR`: a tenant the catalog does not know falls back to that baseline, and without the catalog wired in (the in-memory replay case) the same `pt-BR` applies.

The query uses the configuration stored for the account, not whatever the catalog says at query time. So if a tenant's locale changes, its existing accounts stay indexed in the old language until you rebuild the projection.

## Why a composite GIN

The main index is a GIN over `(tenant_id, account_id, document)`, with the `btree_gin` extension covering the two scalar columns:

```sql
CREATE INDEX ix_statement_search_document ON statement_search_lines USING gin (tenant_id, account_id, document);
```

A multicolumn GIN does not care about column order, and Postgres combines all three conditions in a single bitmap: the tenant filter, the account filter and the text match. A partial index per tenant (`WHERE tenant_id = 'br'`) would need new DDL every time a tenant joins, which does not scale with the catalog. A GIN on `document` alone would find the word across every tenant and filter afterwards, so its cost would grow with the whole platform's volume instead of the account's.

The plan depends on the account's size, and this was checked on the local Postgres 16. For a small account the planner prefers the primary key, a btree that already starts with `(tenant_id, account_id)` and returns few rows to filter, which is the cheap choice. For a large account, 20 thousand rows out of 40 thousand, it uses `ix_statement_search_document` with all three conditions in the `Index Cond`, and a test locks that case in.

## Typo tolerance

When the words match no line at all, the search tries again with trigrams (`pg_trgm`) over a `fuzzy` column that holds the merchant and the reference in lower case without accents. It has its own composite GIN, `(tenant_id, account_id, fuzzy gin_trgm_ops)`, and the query uses the `<%` operator with `pg_trgm.word_similarity_threshold` set to 0.4 for that transaction only. The default of 0.6 left "padria" short of "Padaria Estrela" (similarity 0.5).

The fallback only runs when the full text search finds nothing on any page and the query has at least 3 characters. A real match is never mixed with near misses, and the extra cost is limited to searches that were going to come back empty anyway.

## Consistency

Search is eventually consistent, like the statement without `X-Min-Revision`: a line you just wrote shows up once the projection reaches it. The route does not accept `X-Min-Revision`, so if you need your own write right away, read the statement with that header ([CONSISTENCY-PER-OPERATION.md](CONSISTENCY-PER-OPERATION.md)).

## Merchant autocomplete

While the customer types, the app can ask for merchants this account has already seen:

```http
GET /accounts/{id}/statement/merchants?prefix=pad&limit=8
```

You get back at most `limit` distinct merchants (1 to 10, 8 by default). Each one carries the name as it appeared on its most recent line, how many lines it has (`uses`), when the last one happened (`lastSeenAt`), a `score` and a `match`. The `match` is `prefix` when the name, or one of its words, starts with what was typed, and `fuzzy` when only trigram similarity found it. Accents and case are ignored on both sides, so `pao d` suggests "Pão de Açúcar" and `cic` suggests "Café Padre Cícero". `prefix` must have 1 to 50 characters, otherwise you get 400 `search.invalid_prefix`, and a `limit` out of range is 400 `search.invalid_limit`.

The order never changes: names that start with the prefix come first, then names with a word that starts with it, and inside each group the most used merchant wins. Typo tolerance kicks in only from 3 characters on, and it only fills the list after the prefix matches, using `word_similarity` with the same 0.4 threshold as the search. That is why `padria` still suggests "Padaria Estrela" while `padr` puts "Padre Ramos Livraria" first, since that one is a real match. The `LIKE` wildcards a customer might type (`%`, `_` and the backslash) are escaped, so `50%` does not match "500 Bar" as a prefix.

Suggestions never scan the statement lines. The same projection that indexes the lines also keeps `statement_search_merchants`, one row per distinct merchant of each account, keyed by `(tenant_id, account_id, merchant_key)`, where `merchant_key` is the name folded by `SearchText.Fold`. The counter only goes up when the statement line is actually new, because inserting a line that already exists affects nothing and the counter runs in the same transaction. So applying an event again, or rebuilding the projection by replay, gives back the same numbers. Isolation follows the search: the route answers 404 `aggregate.not_found` for another tenant's or another customer's account, and the SQL filters on `tenant_id` and `account_id`.

### Bounded latency

Each query runs in a transaction whose `statement_timeout` is the budget set in `Search:SuggestTimeoutMilliseconds`, 200 ms by default. When the database runs past it, Postgres cancels the query (SQLSTATE `57014`) and the route answers 503 `search.suggest_timeout`. An empty list would claim the merchant does not exist, which would be a lie, whereas a 503 is something the app can simply ignore. The budget covers the query's time on the server, lock waits included, but not the wait for a pooled connection or the network.

The cost follows how many merchants the account has, not the size of the platform. With 50 thousand merchants in the database and 5 thousand of them in one account, the local Postgres 16 planner goes through the primary key, which starts with `(tenant_id, account_id)`, and only filters that account's merchants, both for the prefix query and for the trigram one. A trigram GIN on `merchant_key` was tried and the planner did not pick it at that volume, so it does not exist: it would be write cost with no reads. A hand-run `EXPLAIN ANALYZE` of that scenario took about 5 ms for the trigram query and about 1 ms for the prefix query, but no test locks those numbers in.

A database indexed before the table existed already holds the lines and a checkpoint past them, so the projection would never count those merchants again. To cover that case, `EnsureAsync` fills `statement_search_merchants` once, at the moment it creates the table: it walks the lines of each account in revision order and applies the same rule as the projection, which gives the same rows a replay from scratch would give. After that the table follows the projection alone, and a rebuild (`POST /admin/projections/accounts-statement-search/rebuild`) empties it as well before starting over.

## When search would leave Postgres

Today search and autocomplete live in the same Postgres that other parts of the lab use, and that is on purpose: one less database to run, one transaction for the line and its checkpoint, and an index you can rebuild by replay. The lab would move search to a dedicated engine such as OpenSearch, Elasticsearch, Typesense or Meilisearch when one of these signals shows up, and none of them has been measured here yet:

- Search has to cross accounts, for example support looking for a merchant across every account of a tenant. The current indexes start with `(tenant_id, account_id)` precisely because every query stays inside one account.
- The product asks for things Postgres full text handles poorly, such as synonyms, per-field edit distance, facets and aggregations over millions of rows, or ranking tuned by behavior.
- Index writes start competing with the money path. Every line updates a `tsvector` and two GIN indexes, and the public demo shares one Postgres with transfers.
- Search needs a latency SLO of its own, which the lab cannot give while it shares CPU, memory and I/O with everything else.

In that world the natural path is CDC: Debezium reads `statement_search_lines` and `statement_search_merchants` from the Postgres log, publishes to Kafka, and a consumer writes into the engine. The automated Debezium outbox test ([DUAL-WRITE.md](DUAL-WRITE.md)) shows that this leg works with the connector the lab already ships. You could also feed the engine straight from a new projection over EventStoreDB, with no CDC at all, which removes one hop but copies the logic of `StatementLines.Of` somewhere else.

The cost is concrete, and it shows up in several layers:

- Another stateful cluster to run: backups, version upgrades, memory sized for heap and index cache, and alerts of its own.
- Weaker consistency. The delay becomes the projection lag plus the CDC lag plus the engine's refresh interval (about 1 s by default in OpenSearch), so a search right after a payment may miss the line.
- WAL retention. While the connector is stopped, its replication slot holds WAL on Postgres. That is exactly why a row written while Connect is down arrives when it comes back, and also why a forgotten connector fills the disk.
- At-least-once delivery. The consumer has to upsert by a stable id (`{tenant}:{account}:{revision}`), and the `uses` counter can no longer be a plain increment: it has to be recomputed, or stored together with the line's version.
- Isolation built again. The tenant filter would have to go into every engine query, or each tenant would get its own index with routing, and the ownership 404 would still live in the API.
- Language built again. The engine's analyzers would have to reproduce `lab_portuguese`, `lab_english` and `lab_simple`, and the replay golden would no longer cover what the engine indexes.
- Costlier rebuilds. A rebuild turns into reindexing into a fresh index and swapping an alias, instead of a `TRUNCATE` followed by a replay.

Until one of those signals is measured, Postgres stays the cheapest answer for a search that always runs inside one account.

## What the tests prove

- `tests/Integration/Lab.Accounts.IntegrationTests/StatementSearchTests.cs`, against a real Postgres with a fresh database per test:
  - the merchant outranks the same word in the reference;
  - Portuguese strips accents and folds plural into singular (`farmacias`, `pagamento`, `transferencia`, `cafe sao joao`);
  - English does the same with the tenant's language (`cafe`, `run shoe`, `grocery subscription`);
  - a typo falls back to `fuzzy` only when no word matches, and `none` comes back when nothing does;
  - another tenant and another customer get 404, and a store query with the wrong tenant comes back empty;
  - three pages of 10 cover 23 lines exactly once, in the same order as the whole page, and out-of-range inputs give 400;
  - rebuilding the projection by replay gives back the same results;
  - the `EXPLAIN` of the real query, over 40 thousand rows with fresh statistics, uses `ix_statement_search_document` and has no `Seq Scan`;
  - without Postgres the route answers 503 `search.unavailable`.
- `tests/Integration/Lab.Accounts.IntegrationTests/MerchantAutocompleteTests.cs`, also against a real Postgres with a fresh database per test:
  - a prefix beats a word in the middle, accents and case are ignored, each folded name shows up once, and the line count is right;
  - a typo (`padria`, `mercdo`) still suggests the merchant as `fuzzy`, a real prefix match stays in front, and `50%` does not match "500 Bar" as a prefix;
  - another tenant and another customer get 404, and a store query with the wrong tenant comes back empty;
  - an empty prefix, a prefix that is too long and a `limit` out of range give 400;
  - applying the same line twice and rebuilding the projection by replay keep the same counts;
  - on a database indexed before the suggestions table existed, creating the table fills it from the lines with exactly the rows the projection had written, and running the schema again changes nothing;
  - with the table locked by another transaction, the query is cancelled at the budget, the store reports the time out in under 2 s, the route answers 503 `search.suggest_timeout`, and it goes back to 200 once the lock is released;
  - the `EXPLAIN` of both queries, over 50 thousand merchants with fresh statistics, uses the primary key with `tenant_id` and `account_id` in the `Index Cond` and has no `Seq Scan`.
- `scripts/smoke-public.sh`: on the public demo, which runs search on the same Postgres as transfers, search finds text from a demo account statement and an empty search answers 400.
- `tests/Unit/Lab.Accounts.Tests/StatementSearchTests.cs`: the configuration picked per locale, accent folding, input limits, when the fallback runs and the tenant check inside the service.
- `tests/Unit/Lab.Accounts.Tests/MerchantAutocompleteTests.cs`: the autocomplete limits, prefix folding, trigrams only from 3 characters on, the budget handed to the store, the tenant check inside the service, and a time out turning into a 503, never an empty list.
- `tests/Unit/Lab.Replay.Tests`: the projection is part of the corpus replay, with the golden `accounts-statement-search.json` pinning the indexed rows and each tenant's configuration (English for `uk`, Portuguese for `br` and `default`). The goldens of the other projections did not change when they moved to `StatementLines.Of`.

## What is still unproven

- Latency and volume: only the plans were checked, with 40 thousand rows on one node for search and 50 thousand merchants for autocomplete. No test locks in a response time or the write cost of the indexes; the 5 ms and 1 ms for autocomplete come from a hand-run `EXPLAIN ANALYZE`.
- The one-time fill of the suggestions table runs in a single transaction, holds the schema lock and groups the merchants in memory. It was tested with a few accounts, and the time and memory it takes on a database with millions of lines have not been measured.
- The autocomplete budget bounds the query's time inside Postgres, not the wait for a pooled connection or the network, so the latency the client sees can go past it.
- Suggestion quality was checked on a handful of names. The 0.4 threshold may suggest merchants that are too loosely related in accounts with many short names, and that has not been measured.
- The signals for leaving Postgres are criteria, not measurements: the lab has no load, volume or SLO that shows where a dedicated engine pays for itself, and the CDC path into a search engine has not been built.
- Search runs on the public demo, on the same Postgres as transfers, but it is not wired into the local Compose or Kubernetes; there it only runs in the tests and wherever someone sets `Search:ConnectionString`.
- Ranking quality was checked on a handful of cases. The Portuguese stemmer has known limits: "aluguel" and "aluguéis", for example, do not reduce to the same stem.
- Changing a tenant's locale does not reindex on its own; you have to rebuild the projection.
- Line amounts follow the `decimal` of the statement read model, like `AccountReadModel` itself, not `Money` in minor units.
