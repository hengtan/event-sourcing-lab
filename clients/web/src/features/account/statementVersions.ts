import { FINE, checkJournal, fine, summarizeJournals, type JournalCheck, type JournalSummary, type JournalView } from "./journal";
import type { Line } from "./model";

export type StatementVersion = "customer" | "technical";

export interface CustomerRow {
  line: Line;
  balance: number;
}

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
 * so it never carries an event type, a reference, a stream version or a ledger account. `pending` counts the events the
 * stream already has and the projection has not shown yet, so the screen can say why the closing balance is behind.
 * Sums run in ten-thousandths of the unit, like the journal check, so a long history adds up without float drift.
 */
export function customerStatement(lines: readonly Line[], version: number): CustomerStatement {
  let balance = 0;
  let inflow = 0;
  let outflow = 0;
  const rows: CustomerRow[] = [];
  for (const line of lines) {
    const amount = fine(line.amount);
    balance += amount;
    if (amount === 0) continue;
    if (amount > 0) inflow += amount;
    else outflow += amount;
    rows.push({ line, balance: balance / FINE });
  }
  return {
    from: lines[0]?.at,
    to: lines[lines.length - 1]?.at,
    inflow: inflow / FINE,
    outflow: outflow / FINE,
    closing: balance / FINE,
    rows,
    pending: Math.max(0, version - (lines.length - 1)),
  };
}

export type BlockState = "checked" | "no-postings" | "journal-pending" | "statement-pending";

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
}

export interface TechnicalStatement {
  blocks: TechnicalBlock[];
  debit: number;
  credit: number;
  summary: JournalSummary;
  statementPending: number;
  journalPending: number;
}

/**
 * Builds the statement an engineer or an auditor reads: one block per stream version, joining the statement line and
 * the journal entry that share an id. Both sides are projections of the same stream and either can be behind, so a
 * block says which side is still missing instead of reporting a mismatch: a line that moves money and has no entry yet
 * is `journal-pending`, an entry the statement has not reached is `statement-pending`, and a line that moves nothing,
 * such as the opening, is `no-postings`. Every entry present is checked with the same rules as the line drawer, and
 * the debit and credit totals are summed in ten-thousandths of the unit.
 */
export function technicalStatement(lines: readonly Line[], entries: readonly JournalView[], accountId: string, version: number): TechnicalStatement {
  const byId = new Map(entries.map((entry) => [entry.id, entry]));
  const seen = new Set<string>();
  const blocks: TechnicalBlock[] = lines.map((line, index) => {
    const entry = byId.get(line.id);
    const base = { id: line.id, revision: line.revision ?? index, at: line.at, eventType: line.eventType || entry?.eventType || "", kind: line.kind, correlationId: line.correlationId ?? entry?.correlationId ?? null, line };
    if (!entry) return { ...base, state: fine(line.amount) === 0 ? "no-postings" : "journal-pending" };
    seen.add(entry.id);
    return { ...base, entry, check: checkJournal(entry, { accountId, amount: line.amount }), state: "checked" };
  });
  for (const entry of entries) {
    if (seen.has(entry.id)) continue;
    blocks.push({ id: entry.id, revision: entry.revision, at: entry.at, eventType: entry.eventType, kind: entry.kind, correlationId: entry.correlationId, entry, check: checkJournal(entry), state: "statement-pending" });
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
    statementPending: Math.max(0, version - (lines.length - 1)),
    journalPending: blocks.filter((b) => b.state === "journal-pending").length,
  };
}
