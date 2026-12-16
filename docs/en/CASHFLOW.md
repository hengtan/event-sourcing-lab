# Money in and out, the console chart

Portuguese original: [../ENTRADAS-E-SAIDAS.md](../ENTRADAS-E-SAIDAS.md)

This page explains how the console builds the account's money in and out chart: what counts as money in, how the opening balance stays out, how the card reconciles with the ledger, and what has been tested.

> **In plain words**
>
> - The account detail screen now opens on a two-line weekly chart: what came in and what went out.
> - "Money in" is only money that came from outside, and "money out" is only money that went outside. Moving money between your own accounts doesn't count.
> - The balance step chart is still there, in the **Ledger** (Razão) view, and it's what proves the balance matches the entries.
> - Everything is computed in the browser from the statement the API already returns, with no new endpoint.

## Where it lives

`clients/web/src/features/account`:

| File | Role |
|---|---|
| `cashflow.ts` | Pure aggregation function: weeks and months on the browser's local calendar, the opening balance rule, reconciliation, and date and week titles. Only the last 13 weeks and 12 months are built. |
| `cashflowGeometry.ts` | Round-value axis, separation of near-tied markers and the choice of X axis labels (`planAxis`). |
| `CashflowChart.tsx` | The SVG chart, with every week or month of the window, keyboard handling, the `slider` semantics and the hidden table. |
| `CashflowCard.tsx` | The card: three numbers, the Week and Month selector next to the chart, help text, reconciliation, the "Updating" marker and the short notice for a failed accounts list. |
| `InlineNotice.tsx` | The short in-page notice with a "Try again" button, used for the statement error and the accounts list error. |
| `AccountSkeleton.tsx` | The whole-screen skeleton, shaped like the balance, the card and the list. |
| `useToday.ts` | Returns the start of the local day and changes it at midnight (timer) and when the tab becomes visible again, so the "running week" and the window are recomputed without a reload. |
| `useOwnAccounts.ts` | Reads `GET /accounts` to know which accounts belong to the customer and exposes `ids`, `failed` and `retry`. |
| `src/ui/cashflow.css` | Styles, with light and dark tokens. |

The default view is Money in and out, and the **Flow | Ledger** switch in the section title shows the balance step chart (`balance-chart`), which keeps all its previous behaviour.

## The counting rule

Each statement line is classified exactly once:

| Class | Criterion | Counts as |
|---|---|---|
| Internal | `counterpartyAccountId` is one of the customer's own accounts (list from `GET /accounts`) | nothing |
| Reversed | a transfer debit whose reference has a matching `:refund`, plus the refund itself | nothing |
| Zero amount | a line with amount 0, such as the account opening | nothing |
| Opening | the first plain deposit after the `account-opened` line (see below) | nothing, shown in the reconciliation as "Opening balance" |
| In | any other line with a positive amount | Money in |
| Out | any other line with a negative amount | Money out |

The card help text (`cash.help`) spells this rule out in Portuguese and English, so nobody has to guess.

### Opening balance

The API has no field that marks the opening deposit, so the rule goes by position. The opening deposit is the **first line with a non-zero amount after the `account-opened` line**, as long as it's a plain deposit: positive, with no counterparty and no `:credit` or `:refund` suffix. "After" follows the lines' `revision` when every line has one, which means a statement that arrives in a different array order gives the same answer; without revisions, the order received is kept. If the first movement is a purchase or a transfer credit, no deposit becomes the opening, and if the statement has no opening line, nothing is guessed.

As a result, the numbers match the approved reference design (Bruno: money in 9,534.35 and net +1,157.52, without the 1,640.00 opening deposit), and the help text and the "How it adds up" block say so. An account that only received the opening deposit shows the empty state, with a sentence that explains why.

The known limit is a new account whose first deposit is really income (the first salary, say): that amount is treated as the starting balance, and without a field in the API there's no way to tell the two apart.

## Reconciliation

Amounts are integer minor units, never `float`, and by construction:

```
in - out + internal + reversed + opening = sum of all lines
```

So the only real check is comparing the sum of all lines with the ledger balance. The card shows the result in a collapsed block (`cashflow-rec`), with the message "Matches the account balance" or "Does not match yet" (`cashflow-rec-state`). The block says it covers the **whole history** of the account, with the dates of the first and last line, while the three numbers on the card cover only the chart's window. A line with an invalid date counts in this sum but falls in no week or month, and the block says how many there are. Once open, the block starts with a sentence (`cashflow-rec-lead`) that says where the result comes from: the sum is redone in the browser from the statement lines and compared with the balance the account reports.

While `GET /accounts` is pending the card shows an "Updating" marker (`cashflow-updating`), because during that interval a transfer between own accounts would still be counted as money in or out. The numbers and the chart are **not faded**, because a fade took the figures below the contrast the standard asks for (2.3 to 1 in light); the signal is the marker plus a note for screen readers. That note goes into a status region (`cashflow-updating-live`) that's always in the page and only gets its text after it mounts, which is what screen readers need to speak it. The card doesn't use `aria-busy`.

If the list fails, the numbers stay and a short notice appears inside the card (`cashflow-own-failed`) saying so, with "Try again". The notice has `role="alert"`, like the statement notices, because it changes how you should read the numbers, and a status that's inserted already filled often isn't spoken.

## When a read fails

- **Statement error, ledger 200** (`statement` in `useAccount` is `loading`, `ready` or `failed`): the page stays up, with the balance, the header and the Transfer button, and in place of the card there's a statement error (`statement-failed`, `role="alert"`) with "Try again", which retries only the statement, never the ledger. The badge at the top says "Statement unavailable" instead of "Syncing", and the empty state "No money in or out yet" only appears when the statement really loaded and has no lines.
- **Statement fails on a re-read**: the last data stays on screen with a short notice (`statement-stale`) and the same button, and the badge also says "Statement unavailable".
- **Ledger error**: the full-screen card with "Try again" remains, because without the balance there is nothing to show.
- **Loading**: a skeleton shaped like the real screen (balance, title and switches, the three numbers, the chart area), with no jump when the data arrives and the shimmer stopped by `prefers-reduced-motion`.
- **Account with no events at all**: a single message shows in the flow card, with a "Make a deposit" button, and the transactions tab only appears when there's something to list.

## Window and weeks

- Weeks are ISO weeks on the browser's local calendar, Monday to Sunday. Keys and labels use the local year, month and day, and weeks advance by calendar (not by adding 7 x 24 h), so daylight saving time shifts nothing. A deposit on Sunday at 11 PM in São Paulo stays in the week that just ended, and the dates match the statement and the drawer. Up to 13 weeks or 12 months are built, stepping back from the last line (or from today, if that's later), never from the first line forward. A line dated before 2000 or more than one day after now is treated as undated: it counts in the reconciliation sum, falls in no week and is reported. That way a corrupt timestamp can't freeze the tab or push the real running week out of the window.
- The screen has **one time window**. The three numbers on the card (Money in, Money out and Net) cover exactly the weeks or months drawn, the "Totals from X to Y" line states the period, and the Net label says over how many days it was computed. The 30-day strip that used to sit in the header is gone. The Ledger view has its own window (7, 30 or 90 days) and counts every movement, so its numbers can differ, and the help text says so.
- **Every week is drawn at every width**, with no paging. On a phone a column can be well under 44 px (the test requires at least 24 px with 9 weeks, and more than 14 px with 13 weeks at 320 px), so instead of faking a 44 px column, a tap lands on the week nearest the pointer, and the previous and next buttons are 44 px. The X axis never wraps: the day comes without the month, and the month shows on a second line only when it changes. The first and last labels are always kept; if the labels don't all fit, the middle ones are dropped in a regular step counted back from the last week (the data is never dropped), and the selected week is always drawn. When a partial first or last label has no room for its asterisk the asterisk goes, and the hollow triangle still marks the partial week. The `*` hangs at the right of the number without moving it.
- The current week, or the first one when it starts before the first entry, is **partial** and gets a hollow triangle and an asterisk. The dotted line is narrower, which means only the segment that touches the week or month still running is dotted. A partial first bucket stays solid and is marked only by the hollow triangle and the asterisk, and in Month view the segments between complete months stay solid. The title of a week still running says "through 12 Dec", never a future day, and a title that crosses New Year carries both years.
- On open, the selected week is the latest complete one with movement, or else the latest with movement, and an account with no movement gets the `cashflow-empty` state. If the weeks drawn have no movement but the history does, the card says "No money in or out in this period" with an "Open the ledger" button.
- **Three result states**: Left over (net above zero, solid up triangle), Fell short (below zero, down triangle) and Broke even (exactly zero, including a week with no movement, a neutral bar mark). The legend has five keys and the text read by a screen reader gives the state in lowercase in the middle of the sentence ("net $0.00, broke even").
- Lines are straight between points, so no curve invents a value. When money in and out nearly tie, the two markers are pulled 12 px apart vertically so both stay visible.
- The Y axis uses round values, and the axis ticks and the Net strip labels also write the currency with the small, raised symbol and a gap (`CompactMoney`, same markup as `Money`), in compact notation with one suffix case per language ("K" in English for every currency, "mil" in Portuguese). Net strip labels that would touch are dropped in the same regular step, but the selected one stays, and the exact value is always in the bubble. The text read by screen readers, the hidden table and the aria value text are plain strings.

## Ledger view

The balance step chart kept its previous behaviour and picked up a few improvements: a Y axis fitted to the data (zero only shows when the balance gets near it), a bubble placed away from the line at the cursor and, on a phone, below the chart instead of over it, and cluster markers without the count on a phone. Clusters whose centres would be closer than the gap are merged into one (a late member of one cluster used to sit against the start of the next), and the date axis always has at least three dates, even at 320 px. On a phone the space under the chart is reserved for the tooltip on purpose, so a tap never moves the page below it.

## Accessibility

- The chart is a focusable `slider` (`aria-valuemin` 1, `aria-valuemax` the number of weeks, `aria-valuenow` the selected one, `aria-valuetext` the sentence with the week, the values and the state). A slider makes screen readers in browse mode pass the arrow keys to the page, which a plain group doesn't. Left and right arrows (and up and down) change the week, and `Home` and `End` jump to the first and last. The focus draws a thin outline around the plot area, inset from the axis labels, which are `aria-hidden`. There's no separate live region any more, so nothing is spoken twice.
- A mouse or pen selects on press. A finger selects on release, if it did not travel more than 8 px, or while it drags sideways; a touch that turns into a vertical scroll changes nothing.
- The `cashflow-table` table is visually hidden and lists week, in, out, net and state.
- Each week has an invisible click column, but nothing depends on a pointer alone: the previous and next buttons are 44 px and use `aria-disabled` instead of `disabled`, so focus is not lost at either end. The "How it adds up" summary is 44 px tall on a phone.
- Colour is never the only cue: solid against dashed line, circle against diamond, text in the state chips.
- The selected week label on the X axis is always drawn and in bold.
- `prefers-reduced-motion` turns off the transitions and the skeleton shimmer.
- Forced colors: the pressed Flow, Ledger, Week and Month button uses the system highlight colours, and the tooltip, the chips, the notices and the dividers get a real border, because the shadows that drew them are removed in that mode.
- The two `aside` landmarks (side menu and New operation) have names.
- Amounts always use the `Money` component: a small, raised symbol with a gap, grey cents and an 11 px minimum. At 320 px, six and seven digit amounts reflow onto lines, with no clipping and no horizontal scroll.

## How to test

```bash
cd clients/web
npx tsc -b
npx vitest run src/features/account
npx playwright test e2e/cashflow.spec.ts
```

The `e2e/cashflow.spec.ts` spec mocks the network with `page.route` (ledger, statement and `/accounts`) but still creates a customer through the BFF, so it needs the stack running. It covers keyboard and the slider value text, focus on the end buttons, Week and Month, the Ledger view, the currency symbol, Portuguese and English, light and dark, the empty state, six and seven digit amounts at 320, 360 and 390 px, all nine weeks on a phone with no paging, 13 weeks at 390, 360 and 320 px, a tap landing on the nearest week, a touch that starts a vertical scroll, the first and last axis label at 390, 360 and 320 px in both languages, the symbol in the axis labels, forced colors, the America/Sao_Paulo time zone, the broke even state, the dotted Month segment, a statement error, a failed accounts list, the "Updating" marker with `axe` in the four language and theme combinations, a skeleton with no jump, ledger clusters that never touch, `axe` and measured contrast. Unit tests run with `TZ=UTC` and switch zone per test. The spec doesn't depend on the day you run it either: the browser clock is frozen at noon UTC on December 9, 2026 (`page.clock.setFixedTime`) in the UTC time zone, and the entries are built from that same instant, so labels like "Oct 19 to 25" and the month count stay fixed.

## What is not proven

- A real screen reader: the slider value text and the table were verified only in Chromium, by test, and NVDA with Chrome and VoiceOver with Safari are still to be tried to confirm that the arrows reach the chart and that the status regions are spoken.
- A tab left open for days: the day roll is covered by a unit test with a fake clock, not by waiting for midnight.
- Touch on a real device: on a phone the columns are narrower than 44 px on purpose, and picking the week nearest the pointer was measured in emulated Chromium, not with a finger. That's why the 44 px previous and next buttons are the guaranteed path.
- Real local stack data: the local tenant accepts only BRL and has no demo users, so the screenshots use real statements from the public demo, served by a network mock.
