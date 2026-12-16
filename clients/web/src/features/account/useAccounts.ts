import { useCallback, useEffect, useState } from "react";
import type { AccountsApi } from "../../lib/lab";
import { markFresh } from "../../lib/online";
import { buildSeries } from "../../lib/series";
import type { KnownAccount } from "../../lib/storage";

export interface AccountRow {
  id: string;
  own: boolean;
  balance?: number;
  currency?: string;
  trend?: number[];
  readAt?: number;
}

export const maskOf = (id: string): string => `•••• ${id.slice(-4)}`;

export interface Totals {
  currency: string;
  cents: number;
}

export function totalsOf(rows: readonly AccountRow[]): Totals[] {
  const sums = new Map<string, number>();
  for (const r of rows) {
    if (r.balance === undefined || !r.currency) continue;
    sums.set(r.currency, (sums.get(r.currency) ?? 0) + Math.round(r.balance * 100));
  }
  return [...sums].map(([currency, cents]) => ({ currency, cents }));
}

interface Loaded {
  balance: number;
  currency: string;
  trend?: number[];
  readAt: number;
}

export function useAccountRows(api: Partial<AccountsApi>, known: readonly KnownAccount[], withTrend = false) {
  const [mine, setMine] = useState<string[]>();
  const [ledgers, setLedgers] = useState<Record<string, Loaded>>({});
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const knownKey = known.map((k) => k.id).join(",");

  useEffect(() => {
    let cancelled = false;
    const accounts = api.accounts;
    if (!accounts) {
      setMine([]);
      return;
    }
    void (async () => {
      let own: string[] = [];
      let broken = false;
      try {
        const result = await accounts.GET("/accounts", { params: { header: {} } });
        if (result.data) own = result.data.accounts.map((a) => a.accountId);
        else broken = true;
      } catch {
        own = [];
        broken = true;
      }
      if (cancelled) return;
      setMine(own);
      const ids = [...new Set([...own, ...(knownKey ? knownKey.split(",") : [])])];
      let loaded = 0;
      await Promise.all(
        ids.map(async (id) => {
          try {
            const [ledger, statement] = await Promise.all([
              accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } }),
              withTrend ? accounts.GET("/accounts/{id}/statement", { params: { path: { id }, header: {} } }) : Promise.resolve(undefined),
            ]);
            if (cancelled || !ledger.data) return;
            loaded++;
            const trend = statement?.data ? buildSeries(statement.data.lines, 30).map((b) => b.closeCents) : undefined;
            setLedgers((prev) => ({ ...prev, [id]: { balance: ledger.data.balance, currency: ledger.data.currency, trend, readAt: Date.now() } }));
          } catch {
            return;
          }
        }),
      );
      if (cancelled) return;
      if (loaded > 0 || (ids.length === 0 && !broken)) markFresh();
      setFailed(broken && loaded === 0);
    })();
    return () => {
      cancelled = true;
    };
  }, [api.accounts, knownKey, withTrend, attempt]);

  const retry = useCallback(() => {
    setFailed(false);
    setMine(undefined);
    setAttempt((n) => n + 1);
  }, []);

  const ownIds = mine ?? [];
  const ids = [...new Set([...ownIds, ...(knownKey ? knownKey.split(",") : [])])];
  const rows: AccountRow[] = ids.map((id) => ({ id, own: ownIds.includes(id), balance: ledgers[id]?.balance, currency: ledgers[id]?.currency, trend: ledgers[id]?.trend, readAt: ledgers[id]?.readAt }));
  return { rows, loading: mine === undefined, failed, retry };
}
