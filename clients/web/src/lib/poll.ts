import { useCallback, useEffect, useRef, useState } from "react";
import { explain } from "./errors";

export const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export const schedule: readonly number[] = [400, 800, 1200, 1600, 2000, 2000, 2000, 2000, 2000, 2000, 2000, 2000];

export function useWatch<T>(read: () => Promise<T>, done: (value: T) => boolean, wait: (ms: number) => Promise<void> = sleep, live = false) {
  const [value, setValue] = useState<T>();
  const [error, setError] = useState<string>();
  const [settled, setSettled] = useState(false);
  const [polling, setPolling] = useState(false);
  const doneRef = useRef(done);
  doneRef.current = done;
  const liveRef = useRef(live);
  liveRef.current = live;
  const token = useRef(0);

  const refresh = useCallback(async () => {
    const mine = ++token.current;
    setError(undefined);
    setSettled(false);
    setPolling(true);
    try {
      for (let attempt = 0; ; attempt++) {
        const current = await read();
        if (mine !== token.current) return;
        setValue(current);
        if (doneRef.current(current)) {
          setSettled(true);
          return;
        }
        if (liveRef.current) return;
        const delay = schedule[attempt];
        if (delay === undefined) return;
        await wait(delay);
        if (mine !== token.current) return;
      }
    } catch (e) {
      if (mine === token.current) setError(explain(e));
    } finally {
      if (mine === token.current) setPolling(false);
    }
  }, [read, wait]);

  const pull = useCallback(async () => {
    const mine = token.current;
    try {
      const current = await read();
      if (mine !== token.current) return;
      setValue(current);
      setError(undefined);
      if (doneRef.current(current)) setSettled(true);
    } catch (e) {
      if (mine === token.current) setError(explain(e));
    }
  }, [read]);

  useEffect(() => {
    setValue(undefined);
    void refresh();
    return () => {
      token.current++;
    };
  }, [refresh]);

  return { value, error, settled, polling, refresh, pull };
}
