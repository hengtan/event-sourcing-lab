import { errorCode, newIdempotencyKey } from "@lab/api-client";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { AccountChanged } from "@lab/api-client";
import { explain, messageFor } from "../../lib/errors";
import { markFresh } from "../../lib/online";
import type { AccountsApi, LabStreams } from "../../lib/lab";
import { useStream, type StreamOpener } from "../../lib/useStream";
import { isSynced, type Intent, type Line, type Snapshot } from "./model";

const backoff = [500, 1000, 2000, 2000, 2000];

const FALLBACK_POLL_MS = 10_000;

const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export interface CommandInput {
  intent: Intent;
  amount: number;
  merchant?: string;
}

export function useAccount(api: AccountsApi, id: string, wait: (ms: number) => Promise<void> = sleep, streams?: LabStreams) {
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [lines, setLines] = useState<Line[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [correlationId, setCorrelationId] = useState<string>();
  const [replayed, setReplayed] = useState(false);
  const [missing, setMissing] = useState(false);
  const [statement, setStatement] = useState<"loading" | "ready" | "failed">("loading");
  const [retrying, setRetrying] = useState(false);
  const key = useRef<{ intent: string; value: string } | undefined>(undefined);
  const alive = useRef(true);
  const generation = useRef(0);

  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);

  const readLedger = useCallback(async () => {
    const ledger = await api.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } });
    if (!ledger.data) throw ledger.error;
    const next: Snapshot = { accountId: ledger.data.accountId, balance: ledger.data.balance, version: ledger.data.version, currency: ledger.data.currency };
    return next;
  }, [api, id]);

  const readStatement = useCallback(async (): Promise<Line[] | undefined> => {
    try {
      const result = await api.accounts.GET("/accounts/{id}/statement", { params: { path: { id }, header: {} } });
      return result.data?.lines;
    } catch {
      return undefined;
    }
  }, [api, id]);

  const read = useCallback(async () => {
    const [next, rows] = await Promise.all([readLedger(), readStatement()]);
    return { next, rows };
  }, [readLedger, readStatement]);

  const refresh = useCallback(async () => {
    const mine = ++generation.current;
    try {
      let current = await read();
      for (let attempt = 0; ; attempt++) {
        if (!alive.current || mine !== generation.current) return;
        setSnapshot(current.next);
        if (current.rows) setLines(current.rows);
        setStatement(current.rows ? "ready" : "failed");
        setError(undefined);
        setMissing(false);
        markFresh();
        const delay = backoff[attempt];
        if (!current.rows || isSynced(current.rows, current.next.version) || delay === undefined) return;
        await wait(delay);
        current = await read();
      }
    } catch (e) {
      if (!alive.current || mine !== generation.current) return;
      setMissing(errorCode(e) === "aggregate.not_found");
      setError(explain(e));
    }
  }, [read, wait]);

  useEffect(() => {
    setSnapshot(undefined);
    setLines([]);
    setStatement("loading");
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
        setError(explain(e));
        return false;
      } finally {
        if (alive.current) setBusy(false);
      }
    },
    [api, id, refresh],
  );

  const version = useRef(-1);
  version.current = snapshot?.version ?? -1;
  const retryStatement = useCallback(async () => {
    setRetrying(true);
    try {
      const rows = await readStatement();
      if (!alive.current) return;
      if (!rows) {
        setStatement("failed");
        return;
      }
      setLines(rows);
      setStatement("ready");
      markFresh();
      if (!isSynced(rows, version.current)) void refresh();
    } finally {
      if (alive.current) setRetrying(false);
    }
  }, [readStatement, refresh]);

  const open = useMemo<StreamOpener<AccountChanged> | undefined>(() => (streams ? (events) => streams.account(id, events) : undefined), [streams, id]);
  const live = useStream(open, (change) => {
    if (change.revision > version.current) void refresh();
  });

  useEffect(() => {
    if (live !== "polling") return;
    const timer = setInterval(() => {
      if (document.visibilityState === "visible") void refresh();
    }, FALLBACK_POLL_MS);
    return () => clearInterval(timer);
  }, [live, refresh]);

  const synced = snapshot ? statement === "ready" && isSynced(lines, snapshot.version) : true;
  return { snapshot, lines, synced, statement, retryingStatement: retrying, retryStatement, busy, error, missing, correlationId, replayed, live: live === "live", run, refresh };
}
