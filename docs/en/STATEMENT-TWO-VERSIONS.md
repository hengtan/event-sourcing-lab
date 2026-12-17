# The statement in two versions: customer and technical

Portuguese original: [../EXTRATO-DUAS-VERSOES.md](../EXTRATO-DUAS-VERSOES.md)

This page shows you how the Statement tab on the account screen presents one history to two readers: the customer, who wants to know what came in, what went out and what's left, and whoever audits the system, who wants each stream version next to the ledger entry it produced. It covers where each version reads from, why the customer one never receives anything internal, how both say so when a projection hasn't caught up with the stream yet, and how the technical one tells that lag apart from a real hole.

## Where it lives

The account screen has a new **Statement** tab between **Transactions** and **Details**. If you don't have engineering details on (the sidebar switch) and you aren't an operator or an admin, you only get the customer version, with no switch. With details on, a **Customer / Technical** switch shows up in the tab bar and the screen opens on the technical version.

| File | What it does |
|---|---|
| `clients/web/src/features/account/statementVersions.ts` | Builds both versions from data, with no React: `customerStatement` and `technicalStatement` |
| `clients/web/src/features/account/AccountStatement.tsx` | Renders both versions |
| `clients/web/src/features/account/AccountScreen.tsx` | Adds the tab and the switch, and decides when the journal is read |
| `clients/web/src/features/account/journal.ts` | The balance check both technical panels use, and `useJournal`, which can now read again |

## The customer version

It reads only the statement lines (`GET /accounts/{id}/statement`), the same projection the Transactions tab uses. It shows the period, money in, money out and the closing balance for the whole history, then every movement from oldest to newest with the balance after it, the way a printed bank statement reads. The opening line moves no money, so it's left out, and each movement is named by `describeKind`, the function the list's `describeLine` delegates to (the merchant, the masked destination account or the kind in plain words). It takes only the kind, the merchant and the already masked account, because that's all a `CustomerLine` holds.

What it never renders: event type, reference, stream version, correlation ID, ledger account code or name, and a full account ID. Hiding those with CSS isn't enough, because copied text, a screen reader or a printout would still carry them. So each line is projected down to a `CustomerLine` before anything is drawn. It keeps only the position, the kind in the customer's terms, the amount, the date, the merchant and the other account already masked. The component that draws the customer version receives only that result, so the event type, reference, version, correlation and full ID never reach it, not even in memory. One test checks the exact shape of those lines and that no internal value shows up in the serialized result, and another checks that none of them reaches the DOM. The outer component, `AccountStatement`, still receives the whole lines and the journal, because it's the one that builds both versions.

Sums run in ten-thousandths of the unit, the same step the journal check uses, so a long run of cents doesn't drift the way floating point would.

## The technical version

It joins each statement line with the journal entry (`GET /accounts/{id}/journal`) that shares its stable ID and draws one block per stream version: the version (`v03`), the event type, the time, the amount, the postings with debit or credit and the ledger account code and name, the "debits minus credits" line, the **Balanced** or **Check failed** stamp with the named problem, and the correlation ID. Above the blocks you get the stream version, how many lines the statement holds, how many entries the journal holds, total debits, total credits and the "N of M entries balance" line.

The check is the same one the line drawer runs (`checkJournal`): at least two postings, exactly one positive side per posting, debits equal to credits, and this account's postings adding up to the line amount. In other words, the technical view doesn't invent a rule, it applies the existing one to the whole statement.

The journal is only read while the technical version is on screen (or when the drawer and the Details tab already needed it). A regular customer never triggers that read.

## Being honest about projection lag

The statement and the journal are two projections of the same event stream, and either can trail it for a moment. The console already showed this at the top ("Syncing") by comparing `lines.length - 1` with the ledger `version`. Both statement versions carry that comparison down to the detail:

- **Customer**: when the stream has versions above the highest one the statement holds, you see "N more movements are still on their way to this statement. The balance at the top already includes them." The closing balance stays the sum of the lines the statement actually has. It isn't patched with the balance at the top, because making up a line that hasn't arrived is worse than saying it's on its way.
- **Technical**: each block says which side is missing, and whether that can be lag at all. Both projections apply the events of the category one at a time, in position order (`ProjectionHost` subscribes to the category and calls `ApplyAsync` event by event, and `JournalProjection` either writes an entry or just moves its checkpoint). So a side that already holds a version of this account has already passed every earlier one, and it can only be behind above the highest version it holds:
  - a line that moves money, with no entry, above the journal's highest entry is **Not in the journal yet**;
  - an entry with no line, above the statement's highest line, is **Not in the statement yet** and is checked on its own postings;
  - the same thing missing below that mark is a gap: the block gets the **Check failed** stamp with a note saying the entry (or the line) was lost or overwritten, and an error notice at the top counts the gaps. A line missing in the middle of the statement leaves its entry with no line to be compared with, which is exactly why it can't pass as checked;
  - a line that moves nothing, like the opening, is **No postings**.

  Only real lag stays out of **Check failed**. When the journal is behind, **Read the journal again** fetches it again without reloading the screen, and stays busy (disabled, with `aria-busy`) until the answer arrives. The "versions behind the stream" count also starts from the highest version the statement holds, not from the number of lines, so a line lost in the middle doesn't show up as lag.

## Lines written before they recorded a stream version

Statement lines only started recording the stream version they came from with the commit that made the statement traceable. A line written before that is still in the read model, because a deploy doesn't rebuild projections, and the API returns it with the ID `{account}:legacy-{position}`, while a journal entry has always had the ID `{account}:{version}`. So an older line's ID never points to its entry.

The technical version doesn't guess the pair from the position. A line's position only equals its stream version when no event of the account skipped producing a line, and `HotAccountEnabled` already breaks that. Pairing a line with the wrong entry and checking one against the other would be worse than admitting the pair isn't available here. So:

- an older line that moves money and has no entry with the same ID is **Not paired**, with a neutral badge, the version label `v–` and a note that says why;
- an entry with no line, below the first line that records a version (or at any version, when none does), is **Not paired** while older lines exist, because its line may be one of them, and it's checked on its own postings;
- neither counts as a gap, and an info notice at the top says how many older lines are left unpaired.

Older lines form a prefix of the statement, since the projection only appends lines and every line written since records its version. That means a gap above the first versioned line is still caught on an account that started before the change. The statement lag count still treats an older line's position as its version, the same assumption the "Syncing" badge already made.

The "N of M entries balance" line only counts whether each entry balances on its own postings and, when it has a line, against that line. A gap stays out of that count, because an entry with no line can balance perfectly and a line with no entry has nothing to add up; it shows in the error notice right above and in the block's badge.

If the journal can't be read at all, the technical version says so and offers the same retry, instead of showing an empty statement that would look correct.

The journal belongs to one account. When the screen moves to another account, `useJournal` drops the entries it read for the previous one before the next read answers, so the new statement is never joined with another account's entries. Without that, a failed read on the second account left the first account's entries on screen: the blocks showed false gaps and the notice that the journal couldn't be read never appeared.

## How it was proven

- `statementVersions.test.ts`: order and balance after each movement, the totals, summing without float drift, counting what the statement is missing, the join by ID, the customer line with nothing internal in it, each side's lag above the other's highest version, a hole in the middle of the journal and one in the middle of the statement reported as gaps, the `difference` and `line` problems, an account with only older lines and no gap at all, and an account that starts with older lines where a gap above the first versioned line still shows.
- `journal.test.ts`: `useJournal` stays busy on a second read until the journal answers.
- `AccountStatement.test.tsx`: the customer version contains no event type, reference, correlation, ledger account or version; the lag notice; the technical blocks, stamp, totals and count; a named problem on an unbalanced entry; a gap in the journal and in the statement with the **Check failed** stamp and the error notice; the retry button and its busy state; older lines shown as **Not paired**, with no **Check failed** and no gap notice; a failed journal read; and, on the full screen, that a customer gets no switch and no journal read, while with details on the screen opens on the technical version and switches to the customer one; and that moving to another account whose journal can't be read shows that failure, with no block and no count from the account it left.
- The new rules went through mutation testing: putting the reference and event type back into the customer version, zeroing the lag count, treating a line with no entry as "no postings", summing in floating point, opening the technical version without details on, and dropping the entries the statement hasn't shown yet. The gap fix added seven more: treating a journal gap as lag, treating a statement gap as lag, handing the whole line back to the customer version, counting technical statement lag by the number of lines, counting customer lag by the number of lines, giving a gap the lag badge, and hiding the gap notice. The older-lines fix added six more: marking an older line as a journal gap, marking the entry below it as a statement gap, never reporting the second read as busy, hiding the unpaired notice, dropping the busy state from the button, and showing an older line's position as if it were its version. The account switch fix added one more: keeping the previous account's entries when the screen moves. A test caught every one of them, and the code went back to the original afterwards.
- `e2e/statement-versions.spec.ts` runs in Chrome against an API stubbed in the browser, on desktop and on a 390 px phone: the customer version with nothing internal and no journal read, the notice when the ledger is one version ahead of the statement, the technical version with seven balanced entries and the switch back to the customer one, an entry missing in the middle of the journal shown as **Check failed** rather than lag, and an account of older lines shown as **Not paired** throughout with no **Check failed**, with axe in light and dark (WCAG 2 and 2.1, A and AA) reporting no violations and no horizontal scroll.

## What isn't proven

- Both versions against the real services with a projection that's actually behind. The lag was simulated in the browser.
- A gap produced for real in a database. It was simulated by dropping an entry from the journal response; the rule rests on the order in which projections apply events, read in the code, not on an integration test that deletes a document.
- An account with older lines in a real database. The ID format (`{account}:legacy-{position}`) was read in `AccountEndpoints.cs` and reproduced in the stubbed API; no test runs against the read model that already exists on the VPS.
- Pairing an older line with its entry. The screen deliberately doesn't try, so those movements aren't compared with the journal.
- An account with hot accounts switched on: `HotAccountEnabled` moves the stream version without producing a line, so both versions' lag notice counts that version as pending. That's the same behaviour as the existing "Syncing" badge, and no deploy configuration switches hot accounts on.
- A long history. The screen shows the account's whole history without paging, like the Transactions tab, and the journal endpoint doesn't page either.
- Printing and copying as text, which belong to a separate item. Since the customer version renders nothing internal, a printout of it won't carry anything internal either.
- A real screen reader.
