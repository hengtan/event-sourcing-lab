# Transfer receipt codes

This page shows how every transfer gets a short public code, such as `TRF-8kQ2xzAb`, that a customer can read over the phone, paste into a support chat or type without mistakes, while the internal id stays a GUID. You will also see why the code does not reveal how many transfers a tenant has made, why it is useless for guessing someone else's receipt, and what is still unproven.

Portuguese version: [../CODIGO-DE-COMPROVANTE.md](../CODIGO-DE-COMPROVANTE.md).

## The problem

The transfer id is a 36-character GUID derived from the tenant, the caller and the `Idempotency-Key` (see [MULTITENANCY.md](MULTITENANCY.md)). That works well for machines and badly for people, because nobody reads a GUID out to a support agent. The obvious fix, a sequential number per tenant, solves the length but brings two new problems. The number tells any customer who compares two receipts how much volume the partner bank has, and the next number is somebody else's receipt, so adding one is all it takes to try your luck.

So the code has to be three things at once: short, unique within the tenant, and impossible to use for inferring either the sequence or the code of another transfer.

## How a code is made

A code comes out of three steps, all in `ReceiptCodes` (`src/Services/Transfers/Lab.Transfers.Host/ReceiptCodes.cs`):

1. A per-tenant counter hands out the next number, with no gaps and no repeats, inside the same transaction that stores the receipt.
2. The number goes through a 40-bit Feistel permutation with 4 rounds of HMAC-SHA256 and a key of its own per tenant. Because a permutation is a bijection, two different numbers never map to the same value, and neighbouring numbers map to values with no visible relation.
3. [Sqids](https://sqids.org) (the `Sqids` 3.2.1 package, pinned in `Directory.Packages.props`) writes that value with a 62-character alphabet of letters and digits, shuffled by the same tenant key, with a minimum length of 8. The `TRF-` prefix goes in front.

The tenant key is an HMAC of the service key with the tenant name. That means the same sequence number produces different codes in different tenants, and a code from one tenant tells you nothing about another tenant's codes. Sqids keeps its default blocklist on, which exists to keep common profanity out of the codes.

The code is stored and never decoded. Lookup searches for the exact value in the table, which is why the reversibility of Sqids is never used and never needs to be.

## The trade-off between decodability, collisions and length

| Option | Can it be decoded? | Does it collide? | Length |
|---|---|---|---|
| Plain counter (`TRF-1042`) | Yes, it is the number itself, and it reveals volume | Never | Minimal, grows with volume |
| Sqids over the counter with a secret alphabet | By whoever has the alphabet. Without it, Sqids makes no secrecy promise, and a large sample of sequential codes helps rebuild the shuffle | Never | Short, grows with volume |
| Truncated keyed hash (HMAC of the id in 8 characters) | No | Yes, because of the birthday paradox: at 47 bits there is roughly a 0.2% chance of some collision per million codes in a tenant, so every write has to check and retry | Fixed |
| The design here: counter, keyed permutation and Sqids | Only with the service key | Never under the same key, because the permutation is a bijection. Only after a key change, and then the unique index catches it | Fixed at 8 characters up to about 1.1 trillion transfers per tenant |

The choice takes the best of each row: the counter guarantees uniqueness without relying on luck, the permutation hides the sequence, and Sqids produces short text with no `+`, `/` or `=`, so it fits in a URL. The cost is one more secret to keep and a counter per tenant, which is a hot row in Postgres.

## Where the code lives and why it is issued once

The receipt lives in the `transfer_receipts` table of the Transfers database (`ReceiptStore`), next to the saga state:

- `transfer_id` is the primary key, so each transfer has at most one code. A retry from whoever sent the key lands on the same id, finds the row and returns the same code. Another tenant or customer with the same key lands on a different id, so it gets a receipt of its own.
- The counter lives in `receipt_counters`, one row per tenant, incremented with `INSERT ... ON CONFLICT DO UPDATE ... RETURNING` inside the receipt transaction. If the transaction rolls back, the number rolls back with it, so the sequence has no gaps.
- Two requests with the same key at the same time wait for each other on the counter row. The second one finds the transfer already stored (`ON CONFLICT (transfer_id) DO NOTHING`), rolls back its own transaction and reads the first one's code.
- The unique indexes on `(tenant, code)` and `(tenant, sequence)` have the final say. If a code is already taken, which only happens after a key change, the transaction rolls back to a savepoint and tries the next number, up to 8 times.

`POST /transfers` stores the code before it starts the saga. If the process dies between the two, the retry with the same key finds the code and starts the saga, so the customer never loses the code. A code left without a saga never shows up in a lookup, because the lookup requires the transfer.

## Lookup and who can see it

The code comes back as `receiptCode` in the `202` from `POST /transfers` and in `GET /transfers/{id}`. The public lookup is `GET /receipts/{code}`, which returns the transfer id, the status, the amount, the accounts and the time the code was issued.

Only the customer who started the transfer, inside their own tenant, can read the receipt. Anyone else gets `404 receipt.not_found`, the same answer as for a code that does not exist, so the lookup does not even confirm that a code is valid. A malformed code is refused before it reaches the database, with the same 404. `GET /transfers/{id}` and the stream follow the same owner rule: another customer, even in the same tenant, gets `404 transfer.not_found`. A service of the tenant can still read the transfer, but `receiptCode` shows up for the owner alone.

The lookup goes through the same limiter as every other route, the per-caller sliding window (`RateLimit:Global`, 600 per minute by default), and a burst gets `429` with `Retry-After`. Together with the size of the code space, that leaves blind guessing with no practical chance.

## The key

The key comes from `Transfers:Receipts:CodeKey`, at least 32 bytes long. Without it, the key is derived from `Auth:SigningKey` with a fixed label, so replicas that share the auth key produce the same codes without a new secret. Without either, as in a `dotnet run` with no key at all, the key is random and lives as long as the process. Codes already issued stay valid because they are stored, and a new code that happens to match an old one is replaced thanks to the unique index.

## In the console

The transfer receipt shows the code above the operation id, with a copy button, in Portuguese and English. The operation id stays where it was, with the same `data-testid`, and the code shows up with `data-testid="receipt-code"` only when the server returns one.

### A receipt to keep

Once a transfer reaches a final state, whether it completed, was undone or stopped waiting for someone, the receipt gains a barcode and two buttons: "Copy as text" and "Print or save as PDF". Neither shows up while the transfer is still running, because there's no result to keep yet.

The copied text is a 46-column monospace receipt in the reader's language, built to survive a paste into a chat or an email with its alignment intact. It carries the status, the amount, the date, the fee, the arrival, each step with its outcome and time, the receipt code and the operation id. Accounts only appear masked (`•••• 4242`), so the text never holds a full account id or the name of a ledger account. `transferText` in `clients/web/src/features/transfer/receipt.ts` builds it, and a line that doesn't fit in 46 columns wraps onto two, with the value aligned to the right.

Printing uses the browser itself, which already has the data on screen, so there's no server-rendered PDF. The A4 sheet (`ReceiptSheet`) only joins the page between the `beforeprint` and `afterprint` events, which means a screen reader never meets a second copy of the receipt, and printing from the browser menu or with `Ctrl+P` takes the same path as the button. The listeners for those events go up in a layout effect, in the same commit that puts the print button on the page. A passive effect would only run a moment later, and a print started in that gap would get no sheet: the console tests caught exactly that once in a while. The stylesheet `clients/web/src/styles/print.css` is a file, so it respects the console's `style-src 'self'`, and when printing it hides the sidebar, the top bar, the offline notice, the toasts, the rest of the screen and any open dialog. The sheet always prints light, even when the console is in the dark theme.

The barcode is drawn from the receipt code, or from the operation id when an undone transfer has no code. The same input always draws the same bars, regardless of letter case, and the bars are SVG rectangles with no `style` attribute. It's there so you can recognise the receipt at a glance, not a symbology a barcode scanner can decode: anyone who needs to type it uses the code printed beside it.

## How it is proven

- `tests/Unit/Lab.Transfers.Tests/ReceiptCodesTests.cs`: the same tenant and number always give the same code; 100,000 numbers in one tenant give 100,000 distinct codes; a thousand consecutive codes are not in order, share less than half a character of prefix on average and never differ only in the last character; the same number in two tenants, or under two keys, gives different codes; malformed codes are refused; short keys are refused.
- `tests/Integration/Lab.Transfers.IntegrationTests/TransferReceiptTests.cs`, against a real Postgres: a retry with the same `Idempotency-Key` returns the same code and stores a single row; 60 transfers requested three times each, 12 requests at a time in parallel, end with 60 distinct codes and the sequence from 1 to 60 with no gaps; a code that is already taken is skipped and the next number is used; the owner reads the receipt, while another customer in the same tenant, the same customer in another tenant, an unknown code, a lowercased code and arbitrary text all get 404; no token gets 401; the fourth lookup under a limit of 3 gets 429 with `Retry-After`.
- `tests/Integration/Lab.Transfers.IntegrationTests/TransferKeyScopeTests.cs`, against a real Postgres: the same `Idempotency-Key` sent by another tenant, and by another customer of the same tenant, starts an independent transfer with its own accounts, amount and code, and each caller's retry returns its own.
- `clients/web/src/features/flows.test.tsx`: the code shows on the receipt with the copy button in Portuguese and English, copying puts the code on the clipboard, and with no code from the server nothing shows.
- `clients/web/src/features/transfer/receipt.test.ts`: the copied text fits in 46 columns, matches the expected receipt exactly in Portuguese and reads in English for an English reader, never carries a full account id or a ledger account name, and holds no non-breaking space; the barcode is the same for the same code in upper or lower case and changes when the code changes.
- `clients/web/src/features/transfer/ReceiptPaper.test.tsx`: copying puts the text on the clipboard; the button lays the sheet out before it opens the print dialog and the sheet leaves the page on `afterprint`; printing from the browser menu lays it out too, even when it starts in the same instant the print button reaches the page; a running transfer offers nothing to keep.
- `clients/web/e2e/receipt-print.spec.ts`, in Chrome with the API stubbed in the browser, on the desktop and on a 390 px phone, with axe in the light and dark themes (WCAG 2 and 2.1, A and AA) and no violation: the text read back from the clipboard, the print button calling `window.print`, and the print rendered to PDF by Chrome itself, which fires `beforeprint` on its own, coming out as one A4 page (595 by 842 points) holding only the sheet, for the completed and the undone transfer, even with the saga log open in a dialog.
- Each of these rules was checked with a mutation that breaks the code on purpose and is caught by the tests: dropping the A4 `@page`, leaving the rest of the screen or the dialogs in the print, making the barcode case sensitive, not wrapping long lines, copying the full account id, keeping the non-breaking space, laying the sheet out for a running transfer, forgetting `beforeprint`, listening for it in a passive effect, and laying the sheet out after the print dialog opens.

## What is not proven yet

- The permutation is a 4-round Feistel over 40 bits built here, not a reviewed format-preserving encryption algorithm such as NIST FF1. It hides the sequence from someone looking at codes, but it has not been analysed against someone who deliberately collects many of them.
- The counter row serializes issuing within each tenant. Its throughput has not been measured, including under the transfer load test.
- Key rotation is proven only by the taken-code test, in one process. Replicas running with different keys at the same time have not been tested.
- Printing has only been seen in headless Chrome. Safari, Firefox, a real printer and each system's print dialog weren't tested, and the account statement doesn't have a sheet of its own yet.
- On the public demo, the smoke checks that a completed transfer's code leads back to it and that a malformed code answers 404. Throughput under load is still unmeasured.
