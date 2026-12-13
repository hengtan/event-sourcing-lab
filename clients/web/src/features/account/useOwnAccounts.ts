import { useCallback, useEffect, useState } from "react";
import type { AccountsApi } from "../../lib/lab";

export interface OwnAccounts {
  ids: ReadonlySet<string> | undefined;
  failed: boolean;
  retry: () => void;
}

export function useOwnAccountIds(api: Pick<AccountsApi, "accounts">, scope: string): OwnAccounts {
  const [ids, setIds] = useState<ReadonlySet<string>>();
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    let cancelled = false;
    setIds(undefined);
    setFailed(false);
    void (async () => {
      try {
        const result = await api.accounts.GET("/accounts", { params: { header: {} } });
        if (cancelled) return;
        if (result.data) setIds(new Set(result.data.accounts.map((a) => a.accountId.toLowerCase())));
        else setFailed(true);
      } catch {
        if (!cancelled) setFailed(true);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [api.accounts, scope, attempt]);
  const retry = useCallback(() => setAttempt((n) => n + 1), []);
  return { ids, failed, retry };
}
