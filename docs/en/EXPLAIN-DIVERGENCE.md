# Explaining a divergence with time travel

This page shows you how to ask an AI agent why the ledger and the bank disagree about a payout, and why the tool behind it can read the system's past without ever being able to change it. You'll see how `explain_divergence` is designed, how it rebuilds the state of a given moment from events, and which guardrails limit the damage a misbehaving agent could do.

Versão em português: [../EXPLICAR-DIVERGENCIA.md](../EXPLICAR-DIVERGENCIA.md).

## The problem it solves

Reconciliation compares the bank statement with what the ledger says it settled, and opens an item in the ops queue for every difference ([LEDGER.md](LEDGER.md)). The item tells you the kind of divergence, but not the story behind it. To make sense of a `StatusMismatch`, an operator needs to know what state the payout was in when the divergence showed up, whether the settlement journal existed, how much sat in the clearing account at that moment, and what the bank listed. Pulling that together by hand means opening the stream, the ledger and the statement, which is exactly the kind of reading an agent does well, as long as it can't do anything else.

## How to call it

The tool is part of the MCP server in `Lab.AgentTools.Api` and needs the `ledger:reconciliation:read` scope. It takes input in one of two shapes:

| Shape | Arguments | When to use it |
|---|---|---|
| By item | `itemId` | You have the queue item. The instant defaults to when the item was opened |
| By reference | `currency`, `reference`, `asOf` | You have the bank reference and a date but no open item. The account is the tenant's clearing account in that currency |

Both shapes also accept `revision`, which stops the payout replay at a stream revision, `maxEvents` (1 to 50, default 20) and `windowHours` (1 to 72, default 24). The tenant is never really an argument, because it comes from the token. If the agent sends `tenant` with a different value, the call is denied and logged as `denied`.

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"explain_divergence","arguments":{"itemId":"<item id>","maxEvents":10}}}
```

The answer is JSON with fixed blocks: `target`, `asOf`, `window`, `balanceAsOf` (the rebuilt clearing balance), `payoutAsOf` (the rebuilt payout), `events`, `ledgerEntry` (the settlement journal, or its absence), `bankLine`, `truncated` and `explanation`, which holds `likelyCause`, `summary`, `differenceMinor`, `checks` and `basis`.

## Time travel with event sourcing

In an event-sourced system the current state is a fold over every event, so the state at any past moment is the same fold stopped earlier. The tool relies on that in two places:

- **The payout** is read from its own stream (`payout-<id>`). The Ledger applies only the events whose `OccurredAt` is at or before the requested instant, and only up to `revision` when you pass one, then returns the state `Payout.FromHistory` produces. Each event in the list is flagged `applied` or not, so the agent can see what happened after the instant without it leaking into the rebuilt state.
- **The clearing balance** is the sum of the journal lines dated at or before the requested instant. The ledger only grows, so summing up to a date gives you the balance on that date, the same way `GET /accounts/{id}/balance-at` works in Accounts.

The case that justifies the idea lives in `DivergenceEvidenceTests`. The bank settles a payout without telling anyone, reconciliation opens an item, and two hours later the webhook arrives and the ledger catches up. Asking for the evidence by item returns the payout as `Submitted` and the account without the settlement journal, because that's how the divergence was born. Asking with today's instant returns `Settled` and the journal. Without time travel, the agent would look at the healed state and conclude there was never a problem.

The bank side has no time travel. A bank statement has no history to replay, so the bank line is read as it stands now, and the answer says so in `bankLine.readAsOf`.

## How the likely cause is picked

The explanation comes from pure rules in `DivergenceExplainer`, applied to the evidence:

| Situation | `likelyCause` |
|---|---|
| The bank settled less than the ledger moved to clearing | `fee_deducted_by_bank`, with a negative difference |
| The bank settled more | `bank_settled_more` |
| The bank settled, and at that instant the payout was still requested or submitted | `settlement_not_applied` |
| The bank settled a payout that had already failed | `settled_after_failure`, with a warning that money may have left twice |
| The stream says settled and the journal is missing | `settled_event_without_journal` |
| The bank lists a transfer that no payout of the tenant has | `transfer_unknown_to_ledger` |
| The ledger settled and the bank doesn't list it | `missing_from_bank_statement` |
| The statement couldn't be read | `bank_statement_unavailable`, with no guess |

Every explanation carries a `basis` saying it's a rule-based hypothesis, not a verified cause. The tool lines up the facts and names the most common suspect, and a person still makes the call.

## Why AI tools get read-only scopes

An agent takes in text from outside, and that text can try to give it orders. A queue item, a journal memo or a transfer description all end up in the model's context, and a malicious string in there can say "refund this payout". If the tool can only read, the worst a prompt injection can do is produce a wrong reading, never move money. That's why `AGENTS.md` says agent tools only read, and a tool that writes needs an explicit decision from the owner.

In this repository the guarantee doesn't rest on good intentions. It has three layers:

1. The Ledger endpoint (`GET /ops/divergence-evidence`) only reads. `DivergenceEvidenceService` never opens, converges or closes an item, even when the bank returns an unreadable statement, which in reconciliation would open one. A test checks that balances, the stream, the queue and the bank calls are unchanged after the query.
2. The AgentTools HTTP reader goes through a filter that throws on any method other than GET, before the request leaves the process.
3. `ReadOnlyRules`, in the architecture tests, reads the compiled IL of the evidence service, the tool, the explainer, the HTTP reader and the MCP server, follows every call into lab code, including `async` state machines and lambdas, and fails if any of them reaches a method that writes: the ledger's `PostAsync`, the event store's `AppendAsync`, the queue writes, the bank's `CreateTransferAsync`, any `ICommandHandler`, or `HttpMethod.Post`, `Put`, `Patch` and `Delete`. To prove the scanner sees a write when there is one, the same test points it at `ReconciliationService` and expects to find writes. Adding a queue write inside the evidence service and switching the reader's GET to POST each broke the matching test, and both mutations were reverted.

## How audit and bounds limit the blast radius

Reading without writing can still leak data or get expensive, so the tool adds more guardrails:

- The **tenant scope** comes from the token. The Ledger filters the item, the payout and the journals by the caller's tenant, and another tenant's item answers 404. If a Ledger answer still comes back for another tenant, the tool throws all of it away and logs `denied`.
- The **bounds** are at most 50 events and a 72 hour window in the tool, and at most 200 events and 168 hours in the Ledger, which is the ceiling. A value out of range is refused before anything is read, not quietly clipped. Anything that comes back over the limit is cut again in the tool and flagged in `truncated`.
- The **masking** keeps only the last four characters of the customer id and the transfer id and only the first two and last two of the destination, and it leaves out the item's free text, because people and systems write it and it can carry anything.
- The **audit log** gets one entry per call, in the hash chain that already existed ([AGENTES.md](../AGENTES.md)), with the agent, the tenant, the tool, the arguments and the outcome. The answer itself isn't stored, only its size, so the log never becomes a second copy of the data.

Put together, a compromised agent can at most read divergence evidence for its own tenant, in small pieces, masked, and leaving a trail for every question.

## What the tests prove

- `tests/Unit/Lab.AgentTools.Tests/DivergenceToolTests.cs`: a bank fee becomes `fee_deducted_by_bank` with the right difference; a transfer the ledger doesn't have becomes `transfer_unknown_to_ledger`; the status at the instant and the later events show up for an unapplied settlement; a settlement after a failure warns of the risk; an unreadable bank produces no guess; the customer, destination and transfer id never leave whole; another tenant is denied before the Ledger; an answer for another tenant is discarded; out-of-range bounds are refused before the Ledger; the bounds reach the Ledger and apply again on the way out; the call is audited without the answer.
- `tests/Unit/Lab.Ledger.Tests/DivergenceEvidenceTests.cs`: the rebuild as of the item's instant against today's, stopping at a revision, the amount mismatch, the kind derived without an item, tenant isolation, the bounds, the cut flagged as `truncated`, and no write of any kind, including with an unreadable bank.
- `tests/Architecture/Lab.ArchitectureTests/ReadOnlyRules.cs`: the IL proof described above.
- `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs`: the tool reads a real in-process Ledger with authentication on, only over GET, and the call shows up in the audit log.

## What isn't proven

- The explanation is rule-based and only covers payout divergences. It doesn't read the contracted fee, the exchange rate or the bank's history, so `fee_deducted_by_bank` is the most common suspect, not a confirmed cause.
- The end-to-end test runs with the bank switched off, so with a real Ledger it only proves the `bank_statement_unavailable` path. The cases with a bank line were proven with the scripted bank of the Ledger tests, not with FakeBank or a real bank.
- The IL proof only follows lab code. It doesn't step into third-party libraries, it can't see calls made through reflection or `dynamic`, and nobody has tried to defeat it that way on purpose.
- The balance as of a date reads every journal of the clearing account and sums them in memory. It hasn't been measured at volume, and an account with millions of lines would need a stored balance per period.
- The payout id and the bank reference come out whole, because they're what the question is about. The masking was written for this tool, and the other agent tools still return the Ledger's JSON unmasked.
- The limits in [AGENTES.md](../AGENTES.md) still apply: there's no test with a third-party MCP client, tokens can't be revoked, there's no rate limit, and the service reads with a one-minute operator token per call.
