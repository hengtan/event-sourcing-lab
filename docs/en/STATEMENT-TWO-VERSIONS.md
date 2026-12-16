# The statement in two versions: customer and technical

Portuguese original: [../EXTRATO-DUAS-VERSOES.md](../EXTRATO-DUAS-VERSOES.md)

This page shows you how the Statement tab on the account screen presents one history to two readers: the customer, who wants to know what came in, what went out and what's left, and whoever audits the system, who wants each stream version next to the ledger entry it produced. It covers where each version reads from, why the customer one never receives anything internal, and how both say so when a projection hasn't caught up with the stream yet.

## Where it lives

The account screen has a new **Statement** tab between **Transactions** and **Details**. If you don't have engineering details on (the sidebar switch) and you aren't an operator or an admin, you only get the customer version, with no switch. With details on, a **Customer / Technical** switch shows up in the tab bar and the screen opens on the technical version.

| File | What it does |
|---|---|
| `clients/web/src/features/account/statementVersions.ts` | Builds both versions from data, with no React: `customerStatement` and `technicalStatement` |
| `clients/web/src/features/account/AccountStatement.tsx` | Renders both versions |
| `clients/web/src/features/account/AccountScreen.tsx` | Adds the tab and the switch, and decides when the journal is read |
| `clients/web/src/features/account/journal.ts` | The balance check both technical panels use, and `useJournal`, which can now read again |

## The customer version

It reads only the statement lines (`GET /accounts/{id}/statement`), the same projection the Transactions tab uses. It shows the period, money in, money out and the closing balance for the whole history, then every movement from oldest to newest with the balance after it, the way a printed bank statement reads. The opening line moves no money, so it's left out, and each movement is named by the same `describeLine` the list uses (the merchant, the masked destination account or the kind in plain words).

What it never renders: event type, reference, stream version, correlation ID, ledger account code or name, and a full account ID. Hiding those with CSS isn't enough, because copied text, a screen reader or a printout would still carry them. So the component simply doesn't receive or render those fields, and a test checks that none of them reaches the DOM.

Sums run in ten-thousandths of the unit, the same step the journal check uses, so a long run of cents doesn't drift the way floating point would.

## The technical version

It joins each statement line with the journal entry (`GET /accounts/{id}/journal`) that shares its stable ID and draws one block per stream version: the version (`v03`), the event type, the time, the amount, the postings with debit or credit and the ledger account code and name, the "debits minus credits" line, the **Balanced** or **Check failed** stamp with the named problem, and the correlation ID. Above the blocks you get the stream version, how many lines the statement holds, how many entries the journal holds, total debits, total credits and the "N of M entries balance" line.

The check is the same one the line drawer runs (`checkJournal`): at least two postings, exactly one positive side per posting, debits equal to credits, and this account's postings adding up to the line amount. In other words, the technical view doesn't invent a rule, it applies the existing one to the whole statement.

The journal is only read while the technical version is on screen (or when the drawer and the Details tab already needed it). A regular customer never triggers that read.

## Being honest about projection lag

The statement and the journal are two projections of the same event stream, and either can trail it for a moment. The console already showed this at the top ("Syncing") by comparing `lines.length - 1` with the ledger `version`. Both statement versions carry that comparison down to the detail:

- **Customer**: when the stream has events the statement hasn't shown, you see "N more movements are still on their way to this statement. The balance at the top already includes them." The closing balance stays the sum of the lines the statement actually has. It isn't patched with the balance at the top, because making up a line that hasn't arrived is worse than saying it's on its way.
- **Technical**: each block says which side is missing. A line that moves money and has no entry yet is **Not in the journal yet**; an entry the statement hasn't shown is **Not in the statement yet** and is checked on its own postings; a line that moves nothing, like the opening, is **No postings**. None of these turn into **Check failed**, because lag isn't an error. When the journal is behind, **Read the journal again** fetches it again without reloading the screen.

If the journal can't be read at all, the technical version says so and offers the same retry, instead of showing an empty statement that would look correct.

## How it was proven

- `statementVersions.test.ts`: order and balance after each movement, the totals, summing without float drift, counting what the statement is missing, the join by ID, the three lag states, and the `difference` and `line` problems.
- `AccountStatement.test.tsx`: the customer version contains no event type, reference, correlation, ledger account or version; the lag notice; the technical blocks, stamp, totals and count; a named problem on an unbalanced entry; the retry button; a failed journal read; and, on the full screen, that a customer gets no switch and no journal read, while with details on the screen opens on the technical version and switches to the customer one.
- The new rules went through mutation testing: putting the reference and event type back into the customer version, zeroing the lag count, treating a line with no entry as "no postings", summing in floating point, opening the technical version without details on, and dropping the entries the statement hasn't shown yet. A test caught every one of them, and the code went back to the original afterwards.
- `e2e/statement-versions.spec.ts` runs in Chrome against an API stubbed in the browser, on desktop and on a 390 px phone: the customer version with nothing internal and no journal read, the notice when the ledger is one version ahead of the statement, the technical version with seven balanced entries and the switch back to the customer one, with axe in light and dark (WCAG 2 and 2.1, A and AA) reporting no violations and no horizontal scroll.

## What isn't proven

- Both versions against the real services with a projection that's actually behind. The lag was simulated in the browser.
- A long history. The screen shows the account's whole history without paging, like the Transactions tab, and the journal endpoint doesn't page either.
- Printing and copying as text, which belong to a separate item. Since the customer version renders nothing internal, a printout of it won't carry anything internal either.
- A real screen reader.
