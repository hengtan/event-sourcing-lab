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
  revision: number;
  kind: string;
  at: string;
  reference: string | null;
  postings: PostingView[];
}

const keyOf = (kind: string, at: string, reference: string | null | undefined): string => `${kind}|${Date.parse(at)}|${reference ?? ""}`;

export function matchJournal(lines: readonly Line[], entries: readonly JournalView[]): Map<number, JournalView> {
  const pool = new Map<string, JournalView[]>();
  for (const entry of entries) {
    const key = keyOf(entry.kind, entry.at, entry.reference);
    pool.set(key, [...(pool.get(key) ?? []), entry]);
  }
  const matched = new Map<number, JournalView>();
  lines.forEach((line, index) => {
    const queue = pool.get(keyOf(line.kind, line.at, line.reference));
    const entry = queue?.shift();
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

export function useJournal(api: Pick<AccountsApi, "accounts">, id: string, enabled: boolean, version: number) {
  const [entries, setEntries] = useState<JournalView[]>();
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    if (!enabled) return;
    let alive = true;
    void (async () => {
      try {
        const result = await api.accounts.GET("/accounts/{id}/journal", { params: { path: { id }, header: {} } });
        if (!alive) return;
        if (result.data) {
          setEntries(result.data.entries.map((e) => ({ revision: e.revision, kind: e.kind, at: e.at, reference: e.reference, postings: e.postings.map((p) => ({ ledger: p.ledger, ledgerName: p.ledgerName, accountId: p.accountId ?? null, debit: p.debit, credit: p.credit })) })));
          setFailed(false);
        } else setFailed(true);
      } catch {
        if (alive) setFailed(true);
      }
    })();
    return () => {
      alive = false;
    };
  }, [api, id, enabled, version]);

  return { entries, failed };
}
