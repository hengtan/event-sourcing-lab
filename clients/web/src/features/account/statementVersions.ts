import { FINE, checkJournal, fine, summarizeJournals, type JournalCheck, type JournalSummary, type JournalView } from "./journal";
import { kindOf, type Line } from "./model";
import { maskOf } from "./useAccounts";

export type StatementVersion = "customer" | "technical";

/**
 * What the customer version is allowed to know about a line: its position, the kind in the customer's terms, the amount,
 * the time, the merchant and the other account already masked. A statement line is projected down to this before the
 * customer version is drawn, so the part of the screen that draws it never holds an event type, a reference, a stream
 * version, a correlation id or a full account id, not even in memory.
 */
export interface CustomerLine {
  key: number;
  kind: string;
  amount: number;
  at: string;
  merchant?: string;
  counterparty?: string;
}

export interface CustomerRow {
  line: CustomerLine;
  balance: number;
}

const highest = (lines: readonly Line[]): number => lines.reduce((high, line, index) => Math.max(high, line.revision ?? index), -1);

const customerLine = (line: Line, key: number): CustomerLine => ({
  key,
  kind: kindOf(line),
  amount: line.amount,
  at: line.at,
  ...(line.merchant ? { merchant: line.merchant } : {}),
  ...(line.counterpartyAccountId ? { counterparty: maskOf(line.counterpartyAccountId) } : {}),
});

export interface CustomerStatement {
  from?: string;
  to?: string;
  inflow: number;
  outflow: number;
  closing: number;
  rows: CustomerRow[];
  pending: number;
}

/**
 * Builds the statement a customer reads: only the lines that move money, oldest first, each with the balance after it,
 * plus the money in, money out and closing balance of the whole history. It reads nothing but the statement projection,
 * and each row holds a `CustomerLine`, so the result never carries an event type, a reference, a stream version, a
 * correlation id, a full account id or a ledger account. `pending` counts the stream versions above the highest one
 * the statement holds, so the screen can say why the closing balance is behind.
 * Sums run in ten-thousandths of the unit, like the journal check, so a long history adds up without float drift.
 */
export function customerStatement(lines: readonly Line[], version: number): CustomerStatement {
  let balance = 0;
  let inflow = 0;
  let outflow = 0;
  const rows: CustomerRow[] = [];
  lines.forEach((line, index) => {
    const amount = fine(line.amount);
    balance += amount;
    if (amount === 0) return;
    if (amount > 0) inflow += amount;
    else outflow += amount;
    rows.push({ line: customerLine(line, index), balance: balance / FINE });
  });
  return {
    from: lines[0]?.at,
    to: lines[lines.length - 1]?.at,
    inflow: inflow / FINE,
    outflow: outflow / FINE,
    closing: balance / FINE,
    rows,
    pending: Math.max(0, version - highest(lines)),
  };
}

export type BlockState = "checked" | "no-postings" | "journal-pending" | "statement-pending" | "journal-gap" | "statement-gap" | "unpaired";

export interface TechnicalBlock {
  id: string;
  revision: number;
  at: string;
  eventType: string;
  kind: string;
  correlationId: string | null;
  line?: Line;
  entry?: JournalView;
  check?: JournalCheck;
  state: BlockState;
  legacy: boolean;
}

export interface TechnicalStatement {
  blocks: TechnicalBlock[];
  debit: number;
  credit: number;
  summary: JournalSummary;
  statementPending: number;
  journalPending: number;
  gaps: number;
  unpaired: number;
}

/**
 * Builds the statement an engineer or an auditor reads: one block per stream version, joining the statement line and
 * the journal entry that share an id. Both sides are projections of the same stream, and each applies the events of
 * the category one at a time in position order, so a side that already holds a later version of this account has
 * already passed every earlier one. A missing counterpart is therefore lag only above the highest version that side
 * holds: a line that moves money with no entry is `journal-pending` when its version is above the journal's highest
 * entry and `journal-gap` otherwise, and an entry with no line is `statement-pending` when its version is above the
 * statement's highest line and `statement-gap` otherwise. A gap is a hole in a projection that has moved past it, so
 * the screen reports it as a failed check, never as lag. A line that moves nothing, such as the opening, is
 * `no-postings`. Every entry present is checked with the same rules as the line drawer, and the debit and credit
 * totals are summed in ten-thousandths of the unit.
 *
 * A line written before statement lines carried their stream version has no version of its own, so its id cannot
 * name its entry and the join never guesses one by position. Such a line that moves money is `unpaired`, and so is
 * an entry below the first line that does carry a version while such lines exist, because its line may be one of
 * them. Neither counts as a gap: nothing proves a loss, only that this history cannot be paired here. These lines
 * form a prefix of the statement, since the projection only appends and every line written since carries a version.
 */
export function technicalStatement(lines: readonly Line[], entries: readonly JournalView[], accountId: string, version: number): TechnicalStatement {
  const byId = new Map(entries.map((entry) => [entry.id, entry]));
  const seen = new Set<string>();
  const journalHigh = entries.reduce((high, entry) => Math.max(high, entry.revision), -1);
  const statementHigh = highest(lines);
  const hasLegacy = lines.some((line) => line.revision == null);
  const firstVersioned = lines.reduce((low, line) => (line.revision == null ? low : Math.min(low, line.revision)), Number.POSITIVE_INFINITY);
  const blocks: TechnicalBlock[] = lines.map((line, index) => {
    const entry = byId.get(line.id);
    const legacy = line.revision == null;
    const revision = line.revision ?? index;
    const base = { id: line.id, revision, at: line.at, eventType: line.eventType || entry?.eventType || "", kind: line.kind, correlationId: line.correlationId ?? entry?.correlationId ?? null, line, legacy };
    if (!entry) return { ...base, state: fine(line.amount) === 0 ? "no-postings" : legacy ? "unpaired" : revision > journalHigh ? "journal-pending" : "journal-gap" };
    seen.add(entry.id);
    return { ...base, entry, check: checkJournal(entry, { accountId, amount: line.amount }), state: "checked" };
  });
  for (const entry of entries) {
    if (seen.has(entry.id)) continue;
    const state: BlockState = entry.revision > statementHigh ? "statement-pending" : hasLegacy && entry.revision < firstVersioned ? "unpaired" : "statement-gap";
    blocks.push({ id: entry.id, revision: entry.revision, at: entry.at, eventType: entry.eventType, kind: entry.kind, correlationId: entry.correlationId, entry, check: checkJournal(entry), state, legacy: false });
  }
  blocks.sort((a, b) => a.revision - b.revision);

  let debit = 0;
  let credit = 0;
  for (const entry of entries) {
    for (const p of entry.postings) {
      debit += fine(p.debit);
      credit += fine(p.credit);
    }
  }

  return {
    blocks,
    debit: debit / FINE,
    credit: credit / FINE,
    summary: summarizeJournals(lines, entries, accountId),
    statementPending: Math.max(0, version - statementHigh),
    journalPending: blocks.filter((b) => b.state === "journal-pending").length,
    gaps: blocks.filter((b) => b.state === "journal-gap" || b.state === "statement-gap").length,
    unpaired: blocks.filter((b) => b.state === "unpaired" && b.line).length,
  };
}
