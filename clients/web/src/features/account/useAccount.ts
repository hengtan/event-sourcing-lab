import { newIdempotencyKey } from "@lab/api-client";
import { useCallback, useEffect, useRef, useState } from "react";
import { messageFor, unreachableMessage } from "../../lib/errors";
import type { AccountsApi } from "../../lib/lab";
import { isSynced, type Intent, type Line, type Snapshot } from "./model";

const backoff = [500, 1000, 2000, 2000, 2000];

const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export interface CommandInput {
  intent: Intent;
  amount: number;
  merchant?: string;
}

export function useAccount(api: AccountsApi, id: string, wait: (ms: number) => Promise<void> = sleep) {
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [lines, setLines] = useState<Line[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [correlationId, setCorrelationId] = useState<string>();
  const [replayed, setReplayed] = useState(false);
  const key = useRef<{ intent: string; value: string } | undefined>(undefined);
  const alive = useRef(true);

  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);

  const read = useCallback(async () => {
    const path = { id };
    const [ledger, statement] = await Promise.all([
      api.accounts.GET("/accounts/{id}/ledger", { params: { path, header: {} } }),
      api.accounts.GET("/accounts/{id}/statement", { params: { path, header: {} } }),
    ]);
    if (!ledger.data) throw ledger.error;
    const next: Snapshot = { accountId: ledger.data.accountId, balance: ledger.data.balance, version: ledger.data.version, currency: ledger.data.currency };
    const rows = statement.data?.lines ?? [];
    return { next, rows };
  }, [api, id]);

  const refresh = useCallback(async () => {
    try {
      let current = await read();
      for (let attempt = 0; ; attempt++) {
        if (!alive.current) return;
        setSnapshot(current.next);
        setLines(current.rows);
        setError(undefined);
        const delay = backoff[attempt];
        if (isSynced(current.rows, current.next.version) || delay === undefined) return;
        await wait(delay);
        current = await read();
      }
    } catch (e) {
      if (!alive.current) return;
      setError(e instanceof TypeError ? unreachableMessage : messageFor(e));
    }
  }, [read, wait]);

  useEffect(() => {
    setSnapshot(undefined);
    setLines([]);
    void refresh();
  }, [refresh]);

  const run = useCallback(
    async ({ intent, amount, merchant }: CommandInput) => {
      if (!key.current || key.current.intent !== intent) key.current = { intent, value: newIdempotencyKey() };
      const header = { "Idempotency-Key": key.current.value };
      const path = { id };
      setBusy(true);
      setError(undefined);
      setReplayed(false);
      try {
        const result =
          intent === "deposit"
            ? await api.accounts.POST("/accounts/{id}/deposits", { params: { path, header }, body: { amount } })
            : intent === "withdraw"
              ? await api.accounts.POST("/accounts/{id}/withdrawals", { params: { path, header }, body: { amount } })
              : await api.accounts.POST("/accounts/{id}/card-purchases", { params: { path, header }, body: { amount, merchant: merchant ?? "" } });
        if (!result.data) {
          setError(messageFor(result.error));
          return false;
        }
        key.current = undefined;
        setReplayed(result.response.headers.get("Idempotency-Replayed") === "true");
        setCorrelationId(result.response.headers.get("X-Correlation-Id") ?? undefined);
        setSnapshot((s) => (s ? { ...s, balance: result.data.balance, version: result.data.version } : s));
        await refresh();
        return true;
      } catch (e) {
        setError(e instanceof TypeError ? unreachableMessage : messageFor(e));
        return false;
      } finally {
        if (alive.current) setBusy(false);
      }
    },
    [api, id, refresh],
  );

  const synced = snapshot ? isSynced(lines, snapshot.version) : true;
  return { snapshot, lines, synced, busy, error, correlationId, replayed, run, refresh };
}
