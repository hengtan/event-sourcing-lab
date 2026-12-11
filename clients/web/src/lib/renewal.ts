import { endSession, onSessionEnded, peekSession, rotateSession, subscribeSession, type Session } from "./session";

export const RENEW_LEAD_MS = 60_000;
export const RETRY_MS = 10_000;

export type Exchange =
  | { kind: "renewed"; token: string; refreshToken: string; expiresInSeconds: number }
  | { kind: "rejected" }
  | { kind: "unavailable" };

export interface Renewer {
  renew(rejectedToken?: string): Promise<boolean>;
  stop(): void;
}

export function renewAt(expiresAt: number, now: number): number {
  const remaining = expiresAt - now;
  return now + Math.max(0, remaining - Math.min(RENEW_LEAD_MS, remaining * 0.2));
}

export function createRenewer(
  exchange: (refreshToken: string) => Promise<Exchange>,
  revoke: (ended: Session) => void = () => undefined,
): Renewer {
  let inflight: Promise<boolean> | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let retryAfterFailure = false;

  const run = async (): Promise<boolean> => {
    const live = peekSession();
    if (!live?.refreshToken) return false;
    const spent = live.refreshToken;
    let result: Exchange;
    try {
      result = await exchange(spent);
    } catch {
      result = { kind: "unavailable" };
    }
    if (peekSession()?.refreshToken !== spent) return peekSession() !== undefined;
    if (result.kind === "renewed") {
      retryAfterFailure = false;
      rotateSession({ token: result.token, refreshToken: result.refreshToken, expiresAt: Date.now() + result.expiresInSeconds * 1000 });
      return true;
    }
    if (result.kind === "rejected") {
      endSession(undefined, "expired");
      return false;
    }
    retryAfterFailure = true;
    schedule();
    return false;
  };

  const renew = (rejectedToken?: string): Promise<boolean> => {
    const live = peekSession();
    if (rejectedToken !== undefined && live && live.token !== rejectedToken) return Promise.resolve(true);
    inflight ??= run().finally(() => {
      inflight = undefined;
    });
    return inflight;
  };

  function schedule(): void {
    clearTimeout(timer);
    timer = undefined;
    const live = peekSession();
    if (!live?.refreshToken) {
      retryAfterFailure = false;
      return;
    }
    const now = Date.now();
    const at = retryAfterFailure ? now + Math.min(RETRY_MS, Math.max(1_000, (live.expiresAt - now) / 2)) : renewAt(live.expiresAt, now);
    timer = setTimeout(() => void renew(), Math.max(0, at - now));
  }

  const unsubscribe = subscribeSession(schedule);
  const unsubscribeEnd = onSessionEnded((ended, reason) => {
    if (reason === "idle" && ended.refreshToken) revoke(ended);
  });
  const wake = () => {
    if (typeof document === "undefined" || document.visibilityState === "visible") schedule();
  };
  if (typeof window !== "undefined") {
    window.addEventListener("focus", wake);
    document.addEventListener("visibilitychange", wake);
  }
  schedule();

  return {
    renew,
    stop() {
      clearTimeout(timer);
      unsubscribe();
      unsubscribeEnd();
      if (typeof window !== "undefined") {
        window.removeEventListener("focus", wake);
        document.removeEventListener("visibilitychange", wake);
      }
    },
  };
}
