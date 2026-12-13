# Money: one type, with its currency (decision)

> Decision record. Portuguese: [../DINHEIRO.md](../DINHEIRO.md). Last checked against the code: 13 December 2026.

## Context

The repository had two representations of money that did not talk to each other:

- **Accounts** keeps amounts as `decimal` in major units (reais, pounds). The events (`src/Services/Accounts/Lab.Accounts.Domain/Events.cs`), the aggregate and snapshot balance (`Account.cs`), the commands (`Lab.Accounts.Application/Commands.cs`), the API (`Lab.Accounts.Contracts/AccountContracts.cs`), the Kafka integration event (`IntegrationEvents.cs`) and the transfer (`Lab.Transfers.Contracts/TransferContracts.cs`, `TransferSaga.cs`) are all `decimal`.
- **Ledger** keeps `long` minor units (cents, pence) everywhere (`src/Services/Ledger/Lab.Ledger.Domain/Journal.cs`, `Lab.Ledger.Contracts/LedgerContracts.cs`).

There was no `Money` type and no currency table. In practice three defects got through:

1. **Fractions below one cent.** Accounts accepted `0.001` BRL and `1.5` JPY. The value went into an event, and no minor unit can represent it.
2. **Mixed currencies.** A transfer from a BRL account to a JPY account debited 10 reais and credited 10 yen. The currency was only a 3 letter label and nothing compared the two ends.
3. **Silent overflow.** In the Ledger, `principal * basis points / 10_000` (the term deposit reward) and the card over-capture ceiling could overflow `long` and become another number with no error. The sum of the lines in `Journal.Create` threw (a 500 answer) instead of refusing.

`AGENTS.md` says money is `long` in minor units and never `decimal` for a balance. Accounts does not meet that rule today. This decision does not hide it: it says what changes now and what stays as debt.

## Decision

One `Money` type in `src/BuildingBlocks/Lab.SharedKernel/Money.cs`, with the currency table in `Currency.cs`.

- **Amount in minor units** (`long Minor`) and an **ISO 4217 currency with its exponent**: BRL, USD, EUR and GBP have 2 places, JPY and CLP have 0, KWD and BHD have 3, CLF has 4. A code outside the table is refused (`money.unknown_currency`): without the exponent the amount cannot be stored without guessing.
- **Checked arithmetic.** Add, subtract, negate and multiply throw `OverflowException` instead of wrapping, and throw `CurrencyMismatchException` when two currencies meet. Comparison does too.
- **Basis points** (`ApplyBasisPoints`) compute through `Int128` and truncate toward zero, the same rounding the code already used. The result changes only where it used to overflow.
- **Deterministic allocation** (`Allocate(n)` and `Allocate(ratios)`): each part gets the floor of its exact share, and the units left over go one each to the parts with the largest remainder, ties to the earlier part. The parts always add up to the total. No cent is lost and none is invented.
- **At the API boundary.** `FromMajor(decimal, currency)` converts exactly and refuses an amount with more places than the currency has (`money.too_many_decimals`) or outside the `long` range (`money.out_of_range`). Rounding happens only when the caller asks for a mode (`FromMajor(amount, currency, MidpointRounding)`). `Parse` reads invariant text (`1234.56`, `-0.5`) and refuses a `+` sign, an exponent, a thousands separator, whitespace and non ASCII digits (`money.invalid_format`). `Format` writes exactly the currency's places (`10.50` in BRL, `1500` in JPY).

### Where the type is used (the smallest safe change)

The conversion happens **at the edges**, not in the events:

| Edge | What changed |
|---|---|
| Opening an account | The currency must be in the ISO table. `xyz` used to be accepted, now it is 400 `account.invalid_currency`. |
| Commands of the `Account` aggregate | Deposit, withdrawal, card purchase and transfer turn the `decimal` into a `Money` of the account currency before raising the event. A fraction below the minor unit is 400 `money.too_many_decimals`. A deposit that would take the balance outside the `long` range is 400 `money.out_of_range`. |
| Transfer between accounts | The handler reads the currency of the destination account (same tenant). If it differs, the debit is refused with 422 `account.currency_mismatch` and no money leaves. The saga ends `Compensated` with nothing to undo. |
| Ledger journal | `Journal.Create` requires a currency from the table and adds the lines with `Int128`, so huge lines become `ledger.unbalanced` or pass exactly, never a 500. Term deposit, card and payout make the same currency check. |
| Reward and capture ceiling | `TermDeposit.RewardFor` and `CardPayment.MaxCapture` use `Money.ApplyBasisPoints`. |

### Why the events did not change

The Accounts events keep `amount` as a `decimal` in major units, with the same name and the same version. No upcaster was needed, because nothing in the stored shape changed. What changed is what gets in: from now on every new amount is an exact `Money` of the account currency, so the `decimal` of every new event fits in minor units without loss.

Rewriting the events to `long` would need a new version of each event, an upcaster that multiplies by 10 to the exponent, and a rule for old events with a fraction of a cent, which have no exact conversion. A replay that rounds changes a balance the customer has already seen. Converting at the edges avoids that risk and gives the guarantee that matters (nothing new outside the minor unit) without touching history.

The snapshot (`AccountState`) stayed the same too. An old event with a fraction is still read and added as before: the test `A_stream_recorded_in_the_current_format_replays_unchanged_including_an_amount_finer_than_a_cent` (unit) and its twin against the real EventStoreDB write a stream in the current format, with a v1 deposit, a v2 deposit of `0.005` and the other three operations, and check that the replay gives the same balance and that only exact amounts get in afterwards.

### Public contract

No field changed type or meaning. The Accounts deposit, withdrawal and transfer `POST` operations now declare the 400 response, which already existed in practice (zero or negative amount) and now also covers the fraction. It is an addition to `contracts/openapi/accounts.json`, compatible with current clients. A client that sent a fraction of a cent gets 400 instead of storing an amount that does not exist.

## Consequences

- One definition of currency and exponent for both services. Ledger and Accounts refuse the same unknown currency with the same rule.
- Accounts still speaks `decimal` in the API, the events, the snapshot, the projections and Kafka. Moving the wire format to minor units is a separate step: a new versioned field in the API (for example `amountMinor`) and new event versions with an upcaster.
- An account opened before this change with a code outside the table is still read, but moves no money until its currency joins the table.
- An account with an old fraction in its balance keeps it. The overflow check rounds that balance toward zero, for the check only.

## What is not proven

- There is no account with an unknown currency or a fraction in the public environment; this was not checked against the VPS data.
- The currency table is not the full ISO list. A new currency joins the table with its exponent, and only then can an account be opened in it.
- `PlaidAggregator` (`Lab.Providers`) still converts with a fixed `* 100`. It does not move ledger money and stayed out of this change.
