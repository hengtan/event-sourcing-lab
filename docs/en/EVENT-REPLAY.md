# Replaying events against approved files

This page shows how the lab makes sure a change to a projector or an upcaster can't quietly change what already stored events turn into when they are read. A small corpus of recorded streams goes through every projector, the aggregate folds and the upcaster chain, and the result has to match approved files in the repository byte for byte. Any difference fails the build with a diff you can read.

Portuguese original: [../REPLAY-DE-EVENTOS.md](../REPLAY-DE-EVENTOS.md)

## Why this matters in an event-sourced system

The stream only grows and is never rewritten, so an event stored today will be read by every future version of the code. A projection rebuilt from zero, an upcaster that changes a default or an aggregate fold that starts ignoring an event type all change the balance, the statement or the journal of old accounts, and unit tests rarely catch that because they build new events with the new code. The replay goes the other way: it starts from what is stored and checks what comes out.

## What the suite compares

The project is `tests/Unit/Lab.Replay.Tests` and it needs no infrastructure. The projectors run on the in-memory stores they already support, and the serializer is the one the service itself registers, with the upcasters from `AddAccountsApplication`. That means removing the upcaster registration breaks the replay too.

| Approved file (`golden/`) | Where it comes from |
|---|---|
| `accounts-read-model.json` | `AccountReadModelProjection`: balance, version, statement and what each shard has already swept |
| `accounts-monthly-spending.json` | `MonthlySpendingProjection` |
| `accounts-by-holder.json` | `HolderAccountsProjection` |
| `accounts-journal.json` | `JournalProjection`, the double-entry journal in Accounts |
| `accounts-hot-shards.json` | `HotShardProjection`, the total of each hot-account shard |
| `accounts-tenant-feed.json` | `TenantEventFeedProjection`, the per-tenant feed with the integration envelope |
| `accounts-integration-envelopes.json` | `AccountIntegrationMapper`, what the publisher sends to Kafka |
| `accounts-reconciliation.json` | `Reconciler` over the projected journal and read model, which also has to come out healthy |
| `accounts-aggregates.json` | `Account` and `AccountShard` rebuilt from their streams, through the state snapshot |
| `accounts-upcast-events.json` | Every event stored in an old version, as it comes out of the upcaster chain |
| `ledger-aggregates.json` | `FundHold`, `CardPayment`, `Payout` and `TermDeposit` rebuilt from their streams |
| `ledger-cells.json` | The ledger journals posted through the real `CellRoutedJournalStore` with two cells, with each account's balance per cell and every tenant summing to zero |

A separate test checks that the projections registered in Accounts are exactly the ones the suite covers, so a new projection without an approved file fails the test.

Serialization is deterministic: keys in ordinal order, enums by name, two-space indent and LF line endings. Collections that come from a `HashSet` (references and tokens) are sorted first, and no time of the run gets into a file. The times you see are the events' own, and the reconciliation uses the last time in the corpus as "now".

## The corpus

It's three files in `tests/Unit/Lab.Replay.Tests/corpus/`, about 44 KB in total:

- `accounts.jsonl`, with 56 events from the `account` and `accountshard` categories;
- `ledger.jsonl`, with 32 events from `fund-hold`, `card-payment`, `payout` and `term-deposit`;
- `ledger-journals.jsonl`, with the 29 journals the ledger accepted in the same histories.

Each line keeps the event the way the store keeps it: the type name it was written with and the raw JSON payload, never the class. The histories cover salary, card purchases and a withdrawal; transfers through the real saga, including one to an account that doesn't exist, which debits, fails on the credit and pays back with `:refund`, and one refused for lack of funds; a hot marketplace account with 4 shards, 16 sales, a withdrawal from the main balance and two sweeps; and in the ledger, a card capture below the authorization followed by a refund, a reversal, a capture above the authorization with a tip and its settlement, fund holds that are captured, released and expired by the expiry worker, a payout settled by webhook, one settled at once and one refused by the bank, and term deposits redeemed at maturity, redeemed early with the reward clawed back and cancelled for lack of funds. The ledger has two tenants, `uk` in the shared cell and `us` in a cell of its own.

One whole account was recorded in the old format: its deposits are stored as `account.money-deposited.v1`, without `channel` or `counterpartyAccountId`, which is the shape from before those fields existed. The upcaster has to bring them back with the `legacy` channel.

On top of that, half of the money events of each type are in the shape from before minor units, with a decimal `amount` and no `currency`, and the other half are in the new shape, alternating inside the same streams. The replay therefore reads every old event with its stream head, as the store does, and runs it through the minor-units upcasters described in [EVENT-VERSIONING.md](EVENT-VERSIONING.md).

The corpus is anonymous by construction. Merchant and destination names are made up (`merchant-grocer-01`, `dest-uk-0001`), there's no email or personal name, and every id, dashed or in the 32-digit format, is replaced by a stable one in order of first appearance (`00000000-0000-4000-8000-000000000001` and so on). The tests in `CorpusTests` check this on every run: no `@`, no id outside the stable format, every event type the services write present in the corpus, every upcaster's source type present and the total size under 2 MB. The one exception to type coverage is `deposit.matured.v1`, because no handler raises it today, and it's listed in the test so that a new producer has to take it off.

## How the corpus is recorded

The corpus comes from `Scenarios.cs`, which runs the histories through the real command handlers, aggregates and sagas, on the in-memory store and a frozen clock. A tapped store keeps every append in the order it was accepted, and a tapped book keeps every journal that was posted. So what's in the corpus is what production code writes, and recording twice produces identical files.

Recording again is a decision, not a build step: the corpus is a fixture and only changes through `make replay-record`, reviewed like code and followed by `make replay-approve`.

## Running and approving

```bash
make replay-test     # compares with the approved files, fails on any difference
make replay-approve  # REPLAY_APPROVE=1: rewrites golden/ and shows what changed in git
make replay-record   # REPLAY_RECORD=1: records the corpus again from the scenarios
```

By default the suite only reads. When a file diverges, the message names the file, the first line that changed, up to 40 lines of diff with `-` for the approved file and `+` for the current output, and the path of the full `*.received.json` left next to the test binaries. Approving in CI is refused: with `CI=true`, `REPLAY_APPROVE=1` fails, because approval happens on a workstation and goes through review of the diff.

In CI the suite runs in the `build-and-unit` job as its own step right after the build, and again inside the solution's `dotnet test`.

## Proof that it catches a regression

Two deliberate breaks, each reverted right after.

In the first, the deposit upcaster filled the channel with `api` instead of `legacy`. Only `accounts-upcast-events` failed, with this diff:

```text
--- golden (approved)  +++ replay (now), first change at line 5:
-     5 |       "channel": "legacy",
+     5 |       "channel": "api",
```

and the same pair at lines 19 and 33, one for each old deposit.

In the second, `SpendingProjector` stopped counting card purchases as spending. `accounts-monthly-spending` failed, with the first account's January spending dropping from 527.55 to 465.00, that account's February entry disappearing because it only had a card purchase, and the second account's February spending dropping from 32.99 to 20.00.

In both cases the other 17 tests passed, which means the failure pointed at the right file.

## What is not proven

- The corpus was recorded from in-memory scenarios, not captured from a real EventStoreDB or from the demo. The demo seed (`scripts/seed-demo.py`) talks HTTP to the running services and wasn't used, and the bank chaos scenarios (`BankChaosTests`) weren't recorded: the failures in the corpus are scripted.
- The events in the old shape (the v1 deposit and the decimal versions) were produced by converting new events back, not by an old binary.
- The projectors run on the in-memory stores. The BSON mapping in Mongo and the `PostgresJournalStore` don't go through the replay, and the cell replay uses one `InMemoryJournalStore` per cell behind the real router.
- The ledger has no event projections: the replay checks the aggregate folds and feeds the recorded journals through the cells, without deriving them from the events.
- Positions in the corpus are the in-memory store's global log positions, not EventStoreDB's category positions.
- An approved file pins the current behavior. It detects change, but it only proves correctness where there's an assertion of its own: the healthy reconciliation and every tenant summing to zero in every cell.
