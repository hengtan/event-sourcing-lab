import { useSyncExternalStore } from "react";

export interface Session {
  token: string;
  customerId: string;
  email: string;
  expiresAt: number;
}

const KEY = "lab.session";
const listeners = new Set<() => void>();

function load(storage: Storage): Session | undefined {
  try {
    const parsed: unknown = JSON.parse(storage.getItem(KEY) ?? "null");
    const s = parsed as Partial<Session> | null;
    return s && typeof s.token === "string" && typeof s.customerId === "string" && typeof s.email === "string" && typeof s.expiresAt === "number" ? (s as Session) : undefined;
  } catch {
    return undefined;
  }
}

let current: Session | undefined = load(sessionStorage);

const notify = () => listeners.forEach((l) => l());

export function getSession(now: number = Date.now()): Session | undefined {
  if (current && current.expiresAt <= now) {
    current = undefined;
    sessionStorage.removeItem(KEY);
  }
  return current;
}

export const getToken = (): string | undefined => getSession()?.token;

export function startSession(session: Session, storage: Storage = sessionStorage): void {
  current = session;
  storage.setItem(KEY, JSON.stringify(session));
  notify();
}

export function endSession(storage: Storage = sessionStorage): void {
  if (!current) return;
  current = undefined;
  storage.removeItem(KEY);
  notify();
}

export function useSession(): Session | undefined {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    () => getSession(),
  );
}
