# Statement search

Portuguese original: [../BUSCA-NO-EXTRATO.md](../BUSCA-NO-EXTRATO.md)

This page shows you how to search the text of an account statement, why the search lives in Postgres while the statement stays in Mongo, and which indexes carry the query. It ends with the tests that prove each part and what is still unproven.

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
- `scripts/smoke-public.sh`: on the public demo, which runs search on the same Postgres as transfers, search finds text from a demo account statement and an empty search answers 400.
- `tests/Unit/Lab.Accounts.Tests/StatementSearchTests.cs`: the configuration picked per locale, accent folding, input limits, when the fallback runs and the tenant check inside the service.
- `tests/Unit/Lab.Replay.Tests`: the projection is part of the corpus replay, with the golden `accounts-statement-search.json` pinning the indexed rows and each tenant's configuration (English for `uk`, Portuguese for `br` and `default`). The goldens of the other projections did not change when they moved to `StatementLines.Of`.

## What is still unproven

- Latency and volume: only the plan was checked, with 40 thousand rows on one node. There is no measurement of response time or of the write cost of the index.
- Search runs on the public demo, on the same Postgres as transfers, but it is not wired into the local Compose or Kubernetes; there it only runs in the tests and wherever someone sets `Search:ConnectionString`.
- Ranking quality was checked on a handful of cases. The Portuguese stemmer has known limits: "aluguel" and "aluguéis", for example, do not reduce to the same stem.
- Changing a tenant's locale does not reindex on its own; you have to rebuild the projection.
- Line amounts follow the `decimal` of the statement read model, like `AccountReadModel` itself, not `Money` in minor units.
