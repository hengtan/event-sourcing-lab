# PCI scope as an invariant

Read this page to see why the platform stays out of card data scope, how each layer rejects a card number, a security code or track data, and which tests prove that none of it shows up in an event, a message, a log or a trace of the card flow. The last section lists what still isn't proven.

Portuguese original: [../ESCOPO-PCI.md](../ESCOPO-PCI.md)

## Why stay out of scope

PCI DSS calls the card number (PAN) cardholder data, and the security code (CVV, CVC), the magnetic stripe track and the PIN block sensitive authentication data. Sensitive authentication data can never be stored after authorization, not even encrypted, and every system that stores, processes or transmits the PAN becomes part of the cardholder data environment, with everything the standard asks of it. So the cheapest decision is the one the industry makes: the platform only ever receives a payment token, the provider does the tokenizing, and the number never touches the code.

That decision was already in the design. The providers' `PaymentRequest` carries a `PaymentMethod` that's a token, like Stripe's test mode `pm_card_visa`, the simulated network authorizes a `CardToken`, and both the Accounts card purchase and the Ledger card authorization take the customer and the merchant, never the card. But a decision without a test is gone with the first new field, and a free-text field such as the merchant or the `reference` accepts whatever the customer sends. This page describes how the rule became an invariant that's checked in four places.

## How the rule is checked

### 1. No contract asks for the card

`scripts/pci-scope.py` walks every contract in `contracts/openapi` and fails when a schema has a property, or an operation has a parameter, named after card data: `pan`, `cardNumber`, `cvv`, `cvc`, `securityCode`, `track1`, `track2`, `trackData`, `pinBlock` and their variants in any case, with `_` or `-`, or ending in one of those names, like `customerCardNumber`. It also fails when an example or a default value carries a card number. The check runs in the CI guardrails job (`make pci-scope`) and inside `scripts/audit-contracts.py`, which checks the contracts regenerated from the running stack.

`tests/Scripts/test_pci_scope.py` proves it fails when it should. It copies the real contracts into a temporary directory, seeds `cardNumber` into `CardPurchaseRequest` and runs the real script, which exits with 1, and it does the same for every spelling, for a `cvv` parameter and for a `4111 1111 1111 1111` example. Names that only look alike, such as `span`, `company`, `panel` and `cardToken`, still pass.

### 2. No type can hold the card

The `CardDataRules` architecture test loads every `Lab.*` assembly in the build output (more than 40 of them, `Lab.CardNetwork` included) and lists every property, field or constructor parameter of any type, whether it's an event, a command, a contract, a message, an entity or an options class, whose name is card data under the same rule the script uses. The list has to come back empty. A second test seeds a record with `CardNumber`, `Cvv` and `Track2` and checks that the rule finds all three and leaves `CardToken` alone.

### 3. No free-text field accepts the card

`CardData` (`src/BuildingBlocks/Lab.SharedKernel/CardData.cs`) decides what counts as card data in arbitrary text. A card number is a run of 13 to 19 digits, either contiguous or split by single spaces or hyphens, that passes the Luhn check and starts with a prefix a card network issues (the BIN heuristic): Visa, Mastercard in the 51 to 55 and 2221 to 2720 ranges, American Express, Diners, Discover, JCB, UnionPay and Maestro. The track 1 (`%B...^`) and track 2 (`;...=`) layouts count on their own.

The rule guards the three free-text fields of the card flow:

| Where | Field | Who rejects it |
|---|---|---|
| Accounts card purchase (`POST /accounts/{id}/card-purchases`) | `merchant` and `reference` | `AuthorizeCardPurchaseHandler`, before the span that records the merchant opens, and again `Account.AuthorizeCardPurchase`, for any caller that goes straight to the domain |
| Ledger card authorization (`POST /card-payments`) | `merchant` | `CardPayment.Authorize`, before any aggregate or journal exists |
| Ledger fund hold (`POST /fund-holds`) | `merchant` | `FundHold.Place` |

The rejection is 400 `card.data_rejected`, and its message never repeats the value or contains a digit. The Accounts handler checks before the domain does because the executor tags the span with `command.merchant` before it calls the aggregate, so if only the domain rejected the request, the number would already be in the trace.

### 4. Nothing leaves the card flow carrying the card

The tests run the card flow and scan everything it produced with the same `CardData`:

| Test | What runs | What gets scanned |
|---|---|---|
| `PciScopeTests` (Accounts) | the handler and the domain in memory, with the number in the merchant, in the `reference` and in both track layouts, then an ordinary flow | the stream's events serialized with their metadata, the integration messages that would go to Kafka, and the spans with their tags and events |
| `PciScopeTests` (Ledger) | an authorization and a fund hold with the number in the merchant | the wallet and the hold account (nothing booked), the aggregate (doesn't exist), the trial balance and the tags of every span |
| `PciScopeApiTests`, in memory | the Accounts host over HTTP: four rejected attempts and one accepted purchase | the responses, the statement and the ledger view, every log record with its state and scopes, every span with its tags, events and baggage, and the account's events |
| `PciScopeApiTests`, against the real infrastructure | the same flow on EventStoreDB, Mongo and Kafka | all of the above, plus the raw EventStoreDB stream (data and metadata), every collection in the test's Mongo database and the Kafka topic's messages with their headers |
| a CI step after the traffic of the contracts and front job | the typed client smoke, which calls every operation, the console and the tour | every container log in the stack, through `python3 scripts/pci-scope.py scan -` |

So that a scan can't pass by finding nothing, every test requires the ordinary "Padaria Central" purchase to be in what it scanned, and the real infrastructure test requires the three events in the raw stream and the three messages on Kafka. The integration test against EventStoreDB, Mongo and Kafka skips itself without the infrastructure and runs in the CI integration job.

## Mutation proofs

Each rule was broken on purpose, the test went red, and the code went back to what it was, with a fresh build before the rerun:

| What was broken | Test that failed |
|---|---|
| the check in `AuthorizeCardPurchaseHandler` removed | the Accounts `PciScopeTests`, in the four cases with the number in the merchant, because the span got `command.merchant` with the card |
| the check in `Account.AuthorizeCardPurchase` removed | `The_domain_rejects_card_data_even_when_a_caller_skips_the_handler` |
| all four checks removed (Accounts and Ledger) | `PciScopeApiTests` (the attempt returned 200) and five of the six Ledger `PciScopeTests` |
| the rejection kept, but the merchant tagged on the span before it | `PciScopeApiTests`, which found the leak in the spans |
| `CardNumber` added to `CardPurchaseRequest` | `CardDataRules`, which named the property and its backing field |
| `forbidden_name` always false in the script | 12 cases of `test_pci_scope.py` |
| Luhn always true, in the script and in `CardData` | the `4111111111111112` case, which stopped being treated as not a card |
| GUIDs and trace ids not set aside before the search | four `CardDataTests` cases, with a GUID, a `traceparent`, a `SpanId` and a `span_id` |
| the names MongoDB gives its collections and indexes not set aside | two `CardDataTests` cases and three of `test_pci_scope.py`, with `index-1-`, `collection-0-` and the negative number |

## Where the heuristic stops

A card number detector always errs one way or the other, so the choices are written down here.

- Hexadecimal ids are full of digits. A 16-character span id made only of decimal digits passes Luhn and the BIN check every so often, and so does a GUID when two of its groups line up. The first draft, which didn't set those ids aside, failed once in one run of the Accounts suite and never again in the runs after it, which fits that kind of false positive. That's why the search ignores a run glued to a letter or a digit, since it's part of a longer token, and why it first sets aside GUIDs, the `traceparent` header and the values of `TraceId`, `SpanId` and `ParentId` (in any case, with `_` or `-`). The cost is that a number written inside one of those fields, or glued to a word as in `Padaria4111111111111111`, gets through.
- MongoDB gives every collection and every index an internal name with a random number of up to 19 digits, as in `collection-0-<number>` and `index-1-<number>`, and writes that name to its log at every start. Every so often the number it draws starts with a network prefix and passes Luhn: that's how the log scan in CI failed on a commit of `main` that touched none of this, with 124 findings that were the same name repeated in the MongoDB log. So those two layouts are set aside before the search as well, including when the number comes out negative and the name carries two hyphens. The cost is the same as for the ids: a number written right after `index-1-` or `collection-0-` gets through, while a card beside the name on the same line is still found.
- Maestro's 63 and 67 ranges are left out, because .NET ticks start with 63 and would read as cards in any log.
- A number with extra digits attached by a space, such as `4111 1111 1111 1111 5`, reads as a single 17-digit run and may be missed.
- A run of 13 to 19 digits that passes Luhn and has a network prefix is rejected in the merchant and in the `reference` even when it isn't a card. That's rare in a merchant field, and the customer gets a stable code telling them to change the text.

## What isn't proven

- Free-text fields outside the card flow don't go through the rule: the `reference` of deposits, withdrawals and transfers, the merchant of a term deposit, and the `Description` and `PaymentMethod` of the providers' `PaymentRequest`, which the Stripe adapter forwards as it gets them.
- In the Ledger, the scan runs in memory. Nobody has scanned the ledger's Postgres or the Ledger's EventStoreDB stream after an attempt with a card. The rejection happens in the domain, before any aggregate or journal exists, but that's an argument, not a test against the real database.
- The CI step that scans the stack's logs only sees the ordinary traffic of the contracts and front job, which never sends a card number. It catches a log that starts printing a number, it doesn't prove the rejection.
- The demo on the VPS hasn't been scanned.
- There's no tokenization vault: the simulated network's token is an opaque string the test picks.
- None of this is a PCI DSS assessment. It's the shape of the control that keeps the code out of scope, with tests that fail when it breaks.
