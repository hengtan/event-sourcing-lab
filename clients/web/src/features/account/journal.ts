import { useEffect, useState } from "react";
import type { AccountsApi } from "../../lib/lab";
import type { Line } from "./model";

export interface PostingView {
  ledger: string;
  ledgerName: string;
  accountId: string | null;
  debit: number;
  credit: number;
}

export interface JournalView {
  id: string;
  revision: number;
  eventType: string;
  counterpartyAccountId: string | null;
  correlationId: string | null;
  kind: string;
  at: string;
  reference: string | null;
  postings: PostingView[];
}

export function matchJournal(lines: readonly Line[], entries: readonly JournalView[]): Map<number, JournalView> {
  const byId = new Map(entries.map((entry) => [entry.id, entry]));
  const matched = new Map<number, JournalView>();
  lines.forEach((line, index) => {
    const entry = byId.get(line.id);
    if (entry) matched.set(index, entry);
  });
  return matched;
}

export function postingTotals(postings: readonly PostingView[]): { debitCents: number; creditCents: number } {
  let debitCents = 0;
  let creditCents = 0;
  for (const p of postings) {
    debitCents += Math.round(p.debit * 100);
    creditCents += Math.round(p.credit * 100);
  }
  return { debitCents, creditCents };
}

export type JournalProblem = "postings" | "amount" | "difference" | "line";

export interface JournalCheck {
  debit: number;
  credit: number;
  difference: number;
  problem?: JournalProblem;
}

export interface JournalSummary {
  total: number;
  balanced: number;
  first?: { revision: number; problem: JournalProblem; difference: number };
}

export const FINE = 10_000;

export const fine = (value: number): number => Math.round(value * FINE);

const oneSided = (p: PostingView): boolean =>
  Number.isFinite(p.debit) && Number.isFinite(p.credit) && p.debit >= 0 && p.credit >= 0 && (fine(p.debit) > 0) !== (fine(p.credit) > 0);

/**
 * Checks in the browser what a journal entry has to satisfy and names the first rule that fails, in a fixed order:
 * at least two postings, every posting with exactly one positive side, debits equal to credits, and the movement on
 * this account equal to the statement line. The order belongs to this screen, so a structural fault is named before
 * a difference in the sums; the server builds these entries balanced and does not report a reason. Sums are compared
 * in ten-thousandths of the unit, the smallest step any currency of the platform has, so two postings of 0.005
 * against one of 0.010 close in a three-decimal currency and a remainder below one cent still counts as a
 * difference in a two-decimal one. The comparison with the line is skipped when no posting names the account.
 */
export function checkJournal(entry: Pick<JournalView, "postings">, against?: { accountId: string; amount: number }): JournalCheck {
  let debit = 0;
  let credit = 0;
  let own = 0;
  let named = false;
  for (const p of entry.postings) {
    debit += fine(p.debit);
    credit += fine(p.credit);
    if (against && p.accountId === against.accountId) {
      named = true;
      own += fine(p.credit) - fine(p.debit);
    }
  }
  const totals = { debit: debit / FINE, credit: credit / FINE, difference: (debit - credit) / FINE };
  if (entry.postings.length < 2) return { ...totals, problem: "postings" };
  if (!entry.postings.every(oneSided)) return { ...totals, problem: "amount" };
  if (debit !== credit) return { ...totals, problem: "difference" };
  if (against && named && own !== fine(against.amount)) return { ...totals, problem: "line" };
  return totals;
}

/**
 * Checks every journal entry of the account. An entry is compared with its statement line only when the two share
 * the same id, so an entry the statement has not caught up with is never reported as a mismatch.
 */
export function summarizeJournals(lines: readonly Line[], entries: readonly JournalView[], accountId: string): JournalSummary {
  const amounts = new Map(lines.map((line) => [line.id, line.amount]));
  let balanced = 0;
  let first: JournalSummary["first"];
  for (const entry of [...entries].sort((a, b) => a.revision - b.revision)) {
    const amount = amounts.get(entry.id);
    const { problem, difference } = checkJournal(entry, amount === undefined ? undefined : { accountId, amount });
    if (!problem) balanced++;
    else first ??= { revision: entry.revision, problem, difference };
  }
  return { total: entries.length, balanced, first };
}

export function useJournal(api: Pick<AccountsApi, "accounts">, id: string, enabled: boolean, version: number) {
  const [entries, setEntries] = useState<JournalView[]>();
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [settled, setSettled] = useState(0);
  const [readFor, setReadFor] = useState(id);

  if (readFor !== id) {
    setReadFor(id);
    setEntries(undefined);
    setFailed(false);
  }

  useEffect(() => {
    if (!enabled) return;
    let alive = true;
    void (async () => {
      try {
        const result = await api.accounts.GET("/accounts/{id}/journal", { params: { path: { id }, header: {} } });
        if (!alive) return;
        setSettled(attempt);
        if (result.data) {
          setEntries(result.data.entries.map((e) => ({ id: e.id, revision: e.revision, eventType: e.eventType, counterpartyAccountId: e.counterpartyAccountId ?? null, correlationId: e.correlationId ?? null, kind: e.kind, at: e.at, reference: e.reference, postings: e.postings.map((p) => ({ ledger: p.ledger, ledgerName: p.ledgerName, accountId: p.accountId ?? null, debit: p.debit, credit: p.credit })) })));
          setFailed(false);
        } else setFailed(true);
      } catch {
        if (!alive) return;
        setSettled(attempt);
        setFailed(true);
      }
    })();
    return () => {
      alive = false;
    };
  }, [api, id, enabled, version, attempt]);

  return { entries, failed, reload: () => setAttempt((n) => n + 1), reloading: attempt !== settled };
}
