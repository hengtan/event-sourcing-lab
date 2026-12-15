# Money: one type, with its currency (decision)

> Decision record. Portuguese: [../DINHEIRO.md](../DINHEIRO.md). Last checked against the code: 13 December 2026.

This record explains how the repository moved to a single `Money` type that carries its currency and that currency's exponent. You'll find the defects that forced the change, where the type is used, why the stored events stayed as they were, and what is still debt.

## Context

The repository had two representations of money that didn't talk to each other:

- **Accounts** keeps amounts as `decimal` in major units (reais, pounds). That covers the events (`src/Services/Accounts/Lab.Accounts.Domain/Events.cs`), the aggregate and snapshot balance (`Account.cs`), the commands (`Lab.Accounts.Application/Commands.cs`), the API (`Lab.Accounts.Contracts/AccountContracts.cs`), the Kafka integration event (`IntegrationEvents.cs`) and the transfer (`Lab.Transfers.Contracts/TransferContracts.cs`, `TransferSaga.cs`).
- **Ledger** keeps `long` minor units (cents, pence) everywhere (`src/Services/Ledger/Lab.Ledger.Domain/Journal.cs`, `Lab.Ledger.Contracts/LedgerContracts.cs`).

Because there was no `Money` type and no currency table, three defects slipped through:

1. Fractions below one cent were accepted. Accounts stored `0.001` BRL and `1.5` JPY in an event, even though no minor unit can represent either value.
2. Currencies got mixed. A transfer from a BRL account to a JPY account debited 10 reais and credited 10 yen, because the currency was just a 3 letter label and nothing compared the two ends.
3. Arithmetic overflowed silently. In the Ledger, `principal * basis points / 10_000` (the term deposit reward) and the card over-capture ceiling could overflow `long` and quietly become a different number. Meanwhile, summing the lines in `Journal.Create` threw an exception, so the caller got a 500 instead of a refusal.

`AGENTS.md` says money is `long` in minor units and never `decimal` for a balance, and Accounts doesn't meet that rule today. This decision doesn't hide that: it says what changes now and what stays on the books as debt.

## Decision

We added a `Money` type in `src/BuildingBlocks/Lab.SharedKernel/Money.cs`, with the currency table in `Currency.cs`. Here's how it behaves:

- It stores the amount in minor units (`long Minor`) together with an ISO 4217 currency and its exponent: BRL, USD, EUR and GBP have 2 places, JPY and CLP have 0, KWD and BHD have 3, and CLF has 4. A code outside the table is refused with `money.unknown_currency`, because without the exponent there's no way to store the amount without guessing.
- Arithmetic is checked. Add, subtract, negate and multiply throw `OverflowException` instead of wrapping around, and any operation that meets two different currencies, comparison included, throws `CurrencyMismatchException`.
- Basis points (`ApplyBasisPoints`) are computed through `Int128` and truncated toward zero, which is the rounding the code already used. So the result only changes in the cases that used to overflow.
- Allocation is deterministic (`Allocate(n)` and `Allocate(ratios)`). Each part gets the floor of its exact share, and the leftover units go one each to the parts with the largest remainder, with ties going to the earlier part. That means the parts always add up to the total: no cent is lost and none is invented.
- At the API boundary, `FromMajor(decimal, currency)` converts exactly and refuses an amount with more places than the currency has (`money.too_many_decimals`) or outside the `long` range (`money.out_of_range`). Rounding only happens when the caller explicitly asks for a mode (`FromMajor(amount, currency, MidpointRounding)`). `Parse` reads invariant text (`1234.56`, `-0.5`) and refuses a `+` sign, an exponent, a thousands separator, whitespace and non ASCII digits (`money.invalid_format`), while `Format` writes exactly the currency's places (`10.50` in BRL, `1500` in JPY).

### Where the type is used (the smallest safe change)

The conversion happens **at the edges**, not in the events:

| Edge | What changed |
|---|---|
| Opening an account | The currency must be in the ISO table. `xyz` used to be accepted; now it gets 400 `account.invalid_currency`. |
| Commands of the `Account` aggregate | Deposit, withdrawal, card purchase and transfer turn the `decimal` into a `Money` in the account currency before raising the event. A fraction below the minor unit gets 400 `money.too_many_decimals`, and a deposit that would push the balance outside the `long` range gets 400 `money.out_of_range`. |
| Transfer between accounts | The handler reads the currency of the destination account (in the same tenant). If it differs, the debit is refused with 422 `account.currency_mismatch` and no money leaves, so the saga ends `Compensated` with nothing to undo. |
| Ledger journal | `Journal.Create` requires a currency from the table and adds the lines with `Int128`, so huge lines either become `ledger.unbalanced` or pass exactly, and never produce a 500. Term deposit, card and payout run the same currency check. |
| Reward and capture ceiling | `TermDeposit.RewardFor` and `CardPayment.MaxCapture` use `Money.ApplyBasisPoints`. |

### Why the events did not change (at the time)

> Update, December 15, 2026: the Accounts money events now store `amountMinor` and `currency`, and the old decimal events are read through an upcaster that fails closed when there is no exact conversion. The three paragraphs below record the decision as it was made; what holds today is in [EVENT-VERSIONING.md](EVENT-VERSIONING.md).

The Accounts events keep `amount` as a `decimal` in major units, with the same name and the same version. No upcaster was needed, because nothing in the stored shape changed. What changed is what's allowed in: from now on every new amount is an exact `Money` in the account currency, so the `decimal` in every new event fits in minor units without loss.

Rewriting the events to `long` would need a new version of each event, an upcaster that multiplies by 10 to the exponent, and a rule for old events with a fraction of a cent, which have no exact conversion. The catch is that a replay that rounds changes a balance the customer has already seen. Converting at the edges avoids that risk and still gives you the guarantee that matters (nothing new outside the minor unit) without touching history.

The snapshot (`AccountState`) stayed the same too, and an old event with a fraction is still read and added up as before. The unit test `A_stream_recorded_in_the_current_format_replays_unchanged_including_an_amount_finer_than_a_cent` and its twin against the real EventStoreDB prove it: both write a stream in the current format, with a v1 deposit, a v2 deposit of `0.005` and the other three operations, then check that the replay gives the same balance and that only exact amounts get in afterwards.

### Public contract

No field changed type or meaning. The Accounts deposit, withdrawal and transfer `POST` operations now declare the 400 response, which already happened in practice for a zero or negative amount and now covers the fraction as well. It's an addition to `contracts/openapi/accounts.json` and stays compatible with current clients: a client that sent a fraction of a cent now gets a 400 instead of storing an amount that doesn't exist.

## Consequences

- Both services now share one definition of currency and exponent, so Ledger and Accounts refuse the same unknown currency with the same rule.
- The Accounts events are already in minor units ([EVENT-VERSIONING.md](EVENT-VERSIONING.md)), but the API, the snapshot, the projections and Kafka still speak `decimal`. Moving the public contract to minor units is a separate step, which needs a new versioned API field (for example `amountMinor`).
- An account opened before this change with a code outside the table can still be read, but it moves no money until its currency joins the table.
- An account that already had a fraction in its balance stops loading once the event with the fraction is read, because the minor-units upcaster fails closed ([EVENT-VERSIONING.md](EVENT-VERSIONING.md)). Only an account loaded from a snapshot taken after that event keeps the fraction, and for it the overflow check rounds the balance toward zero, for the check only.

## What is not proven

- The public environment has no account with an unknown currency or a fraction, though this hasn't been checked against the VPS data.
- The currency table isn't the full ISO list. A new currency has to join the table with its exponent before anyone can open an account in it.
- `PlaidAggregator` (`Lab.Providers`) still converts with a fixed `* 100`. It doesn't move ledger money, so it stayed out of this change.
