import { newIdempotencyKey } from "@lab/api-client";
import { useCallback, useRef, useState } from "react";
import { explain, messageFor } from "./errors";

export interface Sent<R> {
  data?: R;
  error?: unknown;
}

export function useStart<I, R>(send: (input: I, key: string) => Promise<Sent<R>>) {
  const key = useRef<{ signature: string; value: string } | undefined>(undefined);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();

  const start = useCallback(
    async (input: I): Promise<R | undefined> => {
      const signature = JSON.stringify(input);
      if (!key.current || key.current.signature !== signature) key.current = { signature, value: newIdempotencyKey() };
      setBusy(true);
      setError(undefined);
      try {
        const result = await send(input, key.current.value);
        if (!result.data) {
          setError(messageFor(result.error));
          return undefined;
        }
        key.current = undefined;
        return result.data;
      } catch (e) {
        setError(explain(e));
        return undefined;
      } finally {
        setBusy(false);
      }
    },
    [send],
  );

  const clear = useCallback(() => setError(undefined), []);

  return { start, busy, error, clear };
}
