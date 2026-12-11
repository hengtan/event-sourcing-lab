import { useSyncExternalStore } from "react";
import { isPlainEmail, isSafeSubject, isSafeToken } from "./security/ids";

export interface Session {
  token: string;
  customerId: string;
  email: string;
  expiresAt: number;
  refreshToken?: string;
}

export type SignOutReason = "signed_out" | "idle" | "expired" | "unauthorized";

const KEY = "lab.session";
const ENDED_KEY = "lab.session.ended";
export const IDLE_TIMEOUT_MS = 15 * 60 * 1000;
const CHECK_EVERY_MS = 5_000;
const ACTIVITY_EVENTS = ["pointerdown", "keydown", "wheel", "touchstart", "scroll"] as const;
const REASONS: readonly SignOutReason[] = ["idle", "expired", "unauthorized"];

interface Stored extends Session {
  activityAt: number;
}

const listeners = new Set<() => void>();
const notify = () => listeners.forEach((l) => l());
const rotationListeners = new Set<() => void>();
const endListeners = new Set<(ended: Session, reason: SignOutReason) => void>();

export function subscribeSession(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function onTokenRotated(listener: () => void): () => void {
  rotationListeners.add(listener);
  return () => rotationListeners.delete(listener);
}

export function onSessionEnded(listener: (ended: Session, reason: SignOutReason) => void): () => void {
  endListeners.add(listener);
  return () => endListeners.delete(listener);
}

function isSession(value: unknown): value is Session {
  const s = value as Partial<Session> | null;
  return (
    typeof s === "object" &&
    s !== null &&
    isSafeToken(s.token) &&
    isSafeSubject(s.customerId) &&
    isPlainEmail(s.email) &&
    typeof s.expiresAt === "number" &&
    Number.isFinite(s.expiresAt) &&
    (s.refreshToken === undefined || isSafeToken(s.refreshToken))
  );
}

function takeStored(now: number): Stored | undefined {
  try {
    const raw = sessionStorage.getItem(KEY);
    sessionStorage.removeItem(KEY);
    if (!raw) return undefined;
    const parsed: unknown = JSON.parse(raw);
    if (!isSession(parsed)) return undefined;
    const at = (parsed as Partial<Stored>).activityAt;
    return { token: parsed.token, customerId: parsed.customerId, email: parsed.email, expiresAt: parsed.expiresAt, activityAt: typeof at === "number" && Number.isFinite(at) ? at : now };
  } catch {
    return undefined;
  }
}

function forget(storage: Storage, key: string): boolean {
  try {
    storage.removeItem(key);
    return true;
  } catch {
    return false;
  }
}

function readEnded(): SignOutReason | undefined {
  try {
    const saved = sessionStorage.getItem(ENDED_KEY);
    return REASONS.find((r) => r === saved);
  } catch {
    return undefined;
  }
}

function rememberEnded(reason: SignOutReason | undefined): void {
  try {
    if (reason && reason !== "signed_out") sessionStorage.setItem(ENDED_KEY, reason);
    else sessionStorage.removeItem(ENDED_KEY);
  } catch {
    return;
  }
}

let current: Session | undefined;
let epoch = 0;
let activityAt = Date.now();
let ended: SignOutReason | undefined = readEnded();
let ticker: ReturnType<typeof setInterval> | undefined;

function adopt(): void {
  const now = Date.now();
  const stored = takeStored(now);
  if (!stored) return;
  if (stored.expiresAt <= now) return void finish("expired");
  if (now - stored.activityAt >= IDLE_TIMEOUT_MS) return void finish("idle");
  current = { token: stored.token, customerId: stored.customerId, email: stored.email, expiresAt: stored.expiresAt };
  activityAt = stored.activityAt;
  ended = undefined;
  rememberEnded(undefined);
}

function finish(reason: SignOutReason): void {
  const previous = current;
  current = undefined;
  epoch++;
  ended = reason === "signed_out" ? undefined : reason;
  rememberEnded(reason);
  if (ticker) clearInterval(ticker);
  ticker = undefined;
  if (previous) endListeners.forEach((l) => l(previous, reason));
}

export function getSession(now: number = Date.now()): Session | undefined {
  if (!current) return undefined;
  if (current.expiresAt <= now && !current.refreshToken) {
    finish("expired");
    queueMicrotask(notify);
    return undefined;
  }
  if (now - activityAt >= IDLE_TIMEOUT_MS) {
    finish("idle");
    queueMicrotask(notify);
    return undefined;
  }
  return current;
}

export const peekSession = (): Session | undefined => current;

export const getEpoch = (): number => epoch;

export const getToken = (): string | undefined => getSession()?.token;

export const getRefreshToken = (): string | undefined => getSession()?.refreshToken;

export function rotateSession(next: { token: string; refreshToken: string; expiresAt: number }): void {
  if (!current || !isSafeToken(next.token) || !isSafeToken(next.refreshToken) || !Number.isFinite(next.expiresAt)) return;
  current = { ...current, token: next.token, refreshToken: next.refreshToken, expiresAt: next.expiresAt };
  rotationListeners.forEach((l) => l());
  notify();
}

export const getSignOutReason = (): SignOutReason | undefined => ended;

export function recordActivity(now: number = Date.now()): void {
  if (current) activityAt = now;
}

function arm(): void {
  if (ticker || typeof window === "undefined") return;
  ticker = setInterval(() => void getSession(), CHECK_EVERY_MS);
}

export function startSession(session: Session, storage: Storage = sessionStorage): void {
  if (!isSession(session)) return;
  current = { token: session.token, customerId: session.customerId, email: session.email, expiresAt: session.expiresAt, refreshToken: session.refreshToken };
  epoch++;
  activityAt = Date.now();
  ended = undefined;
  forget(storage, KEY);
  forget(storage, ENDED_KEY);
  arm();
  notify();
}

export function endSession(storage: Storage = sessionStorage, reason: SignOutReason = "signed_out"): void {
  forget(storage, KEY);
  if (!current) return;
  finish(reason);
  notify();
}

function persistForReload(): void {
  const live = getSession();
  if (!live) return;
  try {
    const stored: Stored = { token: live.token, customerId: live.customerId, email: live.email, expiresAt: live.expiresAt, activityAt };
    sessionStorage.setItem(KEY, JSON.stringify(stored));
  } catch {
    return;
  }
}

const dropPersisted = (): void => void forget(sessionStorage, KEY);

if (typeof window !== "undefined") {
  adopt();
  if (current) arm();
  for (const name of ACTIVITY_EVENTS) window.addEventListener(name, () => recordActivity(), { passive: true, capture: true });
  window.addEventListener("pagehide", persistForReload);
  window.addEventListener("pageshow", dropPersisted);
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "hidden") persistForReload();
    else {
      dropPersisted();
      void getSession();
    }
  });
  window.addEventListener("focus", () => void getSession());
  import.meta.hot?.dispose(persistForReload);
}

export function useSession(): Session | undefined {
  return useSyncExternalStore(subscribeSession, () => getSession());
}

export function useLoginEpoch(): number {
  return useSyncExternalStore(subscribeSession, getEpoch);
}

export function useSignOutReason(): SignOutReason | undefined {
  useSession();
  return ended;
}
