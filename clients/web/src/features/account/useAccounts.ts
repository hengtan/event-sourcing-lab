import { useEffect, useState } from "react";
import type { AccountsApi } from "../../lib/lab";
import type { KnownAccount } from "../../lib/storage";

export interface AccountRow {
  id: string;
  own: boolean;
  balance?: number;
  currency?: string;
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

export function useAccountRows(api: Partial<AccountsApi>, known: readonly KnownAccount[]) {
  const [mine, setMine] = useState<string[]>();
  const [ledgers, setLedgers] = useState<Record<string, { balance: number; currency: string }>>({});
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
      try {
        const result = await accounts.GET("/accounts", { params: { header: {} } });
        if (result.data) own = result.data.accounts.map((a) => a.accountId);
      } catch {
        own = [];
      }
      if (cancelled) return;
      setMine(own);
      const ids = [...new Set([...own, ...(knownKey ? knownKey.split(",") : [])])];
      await Promise.all(
        ids.map(async (id) => {
          try {
            const ledger = await accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } });
            if (!cancelled && ledger.data) setLedgers((prev) => ({ ...prev, [id]: { balance: ledger.data.balance, currency: ledger.data.currency } }));
          } catch {
            return;
          }
        }),
      );
    })();
    return () => {
      cancelled = true;
    };
  }, [api.accounts, knownKey]);

  const ownIds = mine ?? [];
  const ids = [...new Set([...ownIds, ...(knownKey ? knownKey.split(",") : [])])];
  const rows: AccountRow[] = ids.map((id) => ({ id, own: ownIds.includes(id), balance: ledgers[id]?.balance, currency: ledgers[id]?.currency }));
  return { rows, loading: mine === undefined };
}
