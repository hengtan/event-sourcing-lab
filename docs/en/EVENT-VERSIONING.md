# Event versioning: money in minor units with upcasting

> Portuguese: [../VERSIONAMENTO-DE-EVENTOS.md](../VERSIONAMENTO-DE-EVENTOS.md). Last checked against the code: December 15, 2026.

This page shows how the Accounts money events moved from decimal major units to long minor units without rewriting a single EventStoreDB record, what happens when an old event has no exact conversion, and what the tests do and do not prove about it.

## The problem

The event stream only grows, and nobody edits what is already stored. That means an `account.money-withdrawn.v1` written in 2025 with `"amount": 50.25` will be read by every future version of the code. [MONEY.md](MONEY.md) had already fixed the way in, so nothing new carries a fraction of a cent, but the events still held a `decimal`, which kept Accounts outside the `AGENTS.md` rule that money is a `long` in minor units.

Changing the shape takes two things at once. New code has to write only the new shape, and every old event has to read as if it were new. That second part hides the real difficulty: an old withdrawal never says what currency it is in. Only `AccountOpened`, the first event of the stream, knows, and without the currency you cannot tell whether `50.25` becomes `5025` (BRL), `50250` (KWD) or is simply invalid (JPY).

## The new versions

| Event | Old version (decimal) | New version (minor units) | New fields |
|---|---|---|---|
| Deposit | `account.money-deposited.v1` and `v2` | `account.money-deposited.v3` | `amountMinor`, `currency` |
| Withdrawal | `account.money-withdrawn.v1` | `account.money-withdrawn.v2` | `amountMinor`, `currency` |
| Transfer | `account.money-transferred.v1` | `account.money-transferred.v2` | `amountMinor`, `currency` |
| Card purchase | `account.card-purchase-authorized.v1` | `account.card-purchase-authorized.v2` | `amountMinor`, `currency` |
| Shard sweep | `account.shard-swept.v1` | `account.shard-swept.v2` | `creditedMinor`, `amountMinor`, `currency` |
| Shard credit | `account-shard.credited.v1` | `account-shard.credited.v2` | `amountMinor`, `totalMinor`, `currency` |

The classes live in `src/Services/Accounts/Lab.Accounts.Domain/Events.cs` and hold only the integers and the currency code. Each event's `Amount` property hands back a `Money` built from those fields, and since it is not serialized, the stored JSON has exactly `amountMinor` and `currency`. The aggregates (`Account.cs`, `AccountShard.cs`) turn the command's `decimal` into an exact `Money` in the account's currency and write the new event with it, so no write path produces the old versions anymore.

Because every new event carries its currency, it describes itself. The events already in the store do not, which is why the upcaster needs help.

## An upcaster that reads the start of the stream

The upcasting building block (`src/BuildingBlocks/Lab.EventSourcing/Upcasting.cs`) gained one more interface, `IStreamHeadUpcaster`. On top of the old payload, an upcaster of this kind receives the raw payload of revision 0 of the same stream. A stream's first event never changes once written, so it is a safe source for an immutable fact like the currency.

The store adapter hands over that head, and only when it is needed:

- `EventStoreDbEventStore.ReadStreamAsync` uses event 0 itself when the read starts at the beginning. When it starts in the middle, which is what happens after a snapshot, it reads revision 0 once, and only if one of the events it read needs it.
- `ReadLastAsync`, which the hot account uses to learn a shard's total, does the same for the newest event.
- `EventStoreDbSubscriptionSource`, which feeds every projection, remembers the head of each stream it has seen go by and fetches the ones it is missing.

The cached copy (`StreamHeads`) can never go stale, because revision 0 never changes, and it is capped at 10,000 streams per instance. `EventSerializer.NeedsStreamHead` says whether a type needs the head, so a stream holding only new events never pays for the extra read. When revision 0 can no longer be read, for example after a truncate-before, the adapter does not use the first event left in its place: the head comes back empty and the upcaster fails closed, because a later event can carry a `currency` field too and is not the opening of the stream.

The concrete upcaster is `MinorUnitsUpcaster` (`src/Services/Accounts/Lab.Accounts.Domain/Upcasters.cs`). It reads `currency` from the head, converts each decimal field with `Money.FromMajor(value, currency)`, which is exact or fails, swaps `amount` for `amountMinor` (and `credited` and `total` for their counterparts), and adds `currency`. Upcasters chain, so a v1 deposit first goes through the older upcaster that fills in the `legacy` channel and then through the minor-units one until it reaches v3.

## Fail closed: nothing gets rounded

An old event may have no exact conversion. Before the [MONEY.md](MONEY.md) decision, Accounts accepted `0.005` BRL, and no whole number of cents represents that. Rounding on read would change a balance the customer has already seen, and each version of the code could round differently, so the upcaster does what the rest of the lab does with an uncertain answer ([FAIL-CLOSED.md](FAIL-CLOSED.md)): it refuses instead of guessing.

`MinorUnitsUpcaster` throws `EventUpcastException` when:

- the amount has more decimals than the currency allows (`money.too_many_decimals`);
- the amount does not fit a `long` in minor units (`money.out_of_range`);
- the field is missing or is not a number;
- the stream head has no supported currency, or was not handed over at all.

The consequence is deliberate, and whoever runs the system needs to understand it. An aggregate with such an event does not load when the event is among those that have to be read, so every command on that account fails. The exception is an account with a snapshot taken after the unreadable event: the repository starts from the snapshot, the old event is not read again, and the snapshot balance, which may carry the fraction, still holds. A projection that meets the event stops as well: `ProjectionHost` logs the error and resubscribes from its checkpoint every second, without skipping the event. Since the Accounts projections follow the whole category (`$ce-account`), a single unreadable event holds back every account in that projection until someone fixes it. We watched this happen for real during this work: an integration test that wrote the unreadable event into the `account` category stalled the projections of every test that ran after it against the same EventStoreDB, which is why the fail-closed tests now use a category no projection follows.

The way out for such an event is not to edit the stream. It is to decide the right amount with whoever owns the data and append a new event that compensates, which this repository does not automate yet (see below).

## What stayed the same on purpose

The public contract did not change. The HTTP API, the Kafka integration event (`account.money-deposited.v1` and the others), the tenant feed, the snapshot (`AccountState`) and the read models still speak decimal major units. They now derive that decimal from `Money` through `Money.ToMajor`, which returns the number with exactly the currency's decimals (`1050` BRL becomes `10.50`, not `10.5`). As a result, the JSON that leaves the service is byte for byte what it was whenever the stored amount already had the currency's decimals.

Tenant analytics now takes `amountMinor` straight from the event instead of converting again, and it leaves out a movement whose currency is not the stream's.

## How the tests prove it

| What | Where |
|---|---|
| Every old type becomes the new version with the right exponent (BRL 2, JPY 0, KWD 3, CLF 4) | `tests/Unit/Lab.Accounts.Tests/MinorUnitsUpcasterTests.cs` |
| A fraction, an overflow, a missing field, an unknown currency and a missing head all fail closed | `MinorUnitsUpcasterTests.cs`, `AccountMoneyTests.cs` |
| A whole decimal stream rebuilds the same balance, and with `0.005` the read fails | `AccountMoneyTests.cs` |
| A new event stores `amountMinor` and `currency`, with no `amount` | `AccountMoneyTests.cs`, `EventVersioningTests.cs` |
| An upcaster that needs the head fails without it, and the head is only asked for when needed | `tests/Unit/Lab.BuildingBlocks.Tests/UpcastingTests.cs` |
| Against a real EventStoreDB: a read from the middle of a stream fetches revision 0, the shard's `ReadLastAsync` converts the total, a fraction fails closed, and with revision 0 truncated no other event is taken as the head | `tests/Integration/Lab.Accounts.IntegrationTests/MinorUnitsUpcastingTests.cs` |
| Against real EventStoreDB and MongoDB: a decimal stream appended raw answers the right balance through the API and the read model converges | `RealInfraTests.A_stream_written_with_decimal_amounts_replays_from_eventstoredb_through_the_upcasters_and_only_exact_amounts_get_in_afterwards` |
| A corpus with both shapes side by side reproduces every read golden | `tests/Unit/Lab.Replay.Tests` |

The replay corpus ([EVENT-REPLAY.md](EVENT-REPLAY.md)) was recorded again with half of the money events of each type in the old shape and the other half in the new one, alternating inside the same streams. Every golden for read models, the journal, statement search, analytics, the feed and the integration envelopes stayed byte for byte the same. Only `accounts-upcast-events.json` changed, and for an expected reason: it lists the events read through the upcasters, which now come out with `amountMinor` and `currency`.

Two older tests changed meaning on purpose. The one that claimed a stream with a `0.005` BRL deposit was read with its fraction now claims that the read fails closed, while its exact-amount twin still proves the rebuilt balance is the same (in memory and against EventStoreDB). The analytics test that left the fraction out and moved the checkpoint now proves the event never reaches the projection, because the read stops first.

## What is not proven yet

- Nobody has checked whether the public demo's EventStoreDB holds an event with a fraction of a cent. If it does, the projection for that category stops on the first deploy of this change and the account no longer loads. Before shipping, run a full read of the category with the new code.
- There is no tool to fix an event that fails closed. The path would be a compensating event decided by a person, and that has not been built or tested.
- A rolling deploy has not been tested. An instance running the old code does not understand `account.money-deposited.v3`, so if both versions run together the old one breaks on what the new one wrote. The safe path is to replace every instance at once, and no test checks that.
- The snapshot (`AccountState`), the aggregate balance, the commands, the API, Kafka and the read models are still decimal. Moving them requires versioning the snapshot and the public contract, which is out of scope here.
- An `AccountState` snapshot written before this change with a fraction in its balance still loads: failing closed only catches the old event when it is read, and no test or tool looks for snapshots with a fraction.
- The head cache is capped by count rather than by memory, and the cost of the extra revision 0 read in production has not been measured.
- A projection stuck on an unreadable event only shows up in the log and in a checkpoint that stops moving. There is no dedicated metric or operations item for it.
- The corpus alternates shapes per event type, which is harder than a single cutover in time, but it was not produced by a real old binary: the old events are the new ones converted back by the corpus recorder.
