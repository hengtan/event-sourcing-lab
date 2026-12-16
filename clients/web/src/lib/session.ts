import { useSyncExternalStore } from "react";
import { isPlainEmail, isSafeSubject } from "./security/ids";

export interface Session {
  customerId: string;
  tenantId: string;
  email: string;
  roles: readonly string[];
  expiresAt: number;
}

export type SignOutReason = "signed_out" | "idle" | "expired" | "unauthorized";

export type Probe = { kind: "session"; session: Session } | { kind: "none" } | { kind: "unavailable" };

export interface SessionHooks {
  revoke(): void;
  probe(): Promise<Probe>;
}

const ENDED_KEY = "lab.session.ended";
export const IDLE_TIMEOUT_MS = 15 * 60 * 1000;
export const KEEPALIVE_EVERY_MS = 4 * 60 * 1000;
export const WARM_MAX_MS = 2_000;
const CHECK_EVERY_MS = 5_000;
const ACTIVITY_EVENTS = ["pointerdown", "keydown", "wheel", "touchstart", "scroll"] as const;
const REASONS: readonly SignOutReason[] = ["idle", "expired", "unauthorized"];

const listeners = new Set<() => void>();
const notify = () => listeners.forEach((l) => l());
const endListeners = new Set<(ended: Session, reason: SignOutReason) => void>();

export function subscribeSession(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function onSessionEnded(listener: (ended: Session, reason: SignOutReason) => void): () => void {
  endListeners.add(listener);
  return () => endListeners.delete(listener);
}

export function asSession(value: unknown): Session | undefined {
  const s = value as Partial<Session> | null;
  if (typeof s !== "object" || s === null) return undefined;
  if (!isSafeSubject(s.customerId) || !isPlainEmail(s.email) || !isSafeSubject(s.tenantId)) return undefined;
  if (typeof s.expiresAt !== "number" || !Number.isFinite(s.expiresAt)) return undefined;
  const roles = Array.isArray(s.roles) ? s.roles.filter((r): r is string => typeof r === "string" && isSafeSubject(r)) : [];
  return { customerId: s.customerId, tenantId: s.tenantId, email: s.email, roles, expiresAt: s.expiresAt };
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
let keptAliveAt = Date.now();
let ended: SignOutReason | undefined = readEnded();
let ticker: ReturnType<typeof setInterval> | undefined;
let hooks: SessionHooks | undefined;
let ready = false;
let warm: ((session: Session) => Promise<void>) | undefined;

export function configureSession(next: SessionHooks | undefined): void {
  hooks = next;
}

/**
 * Work to finish, for at most {@link WARM_MAX_MS} (a timer, so a background tab may stretch it a little), between the BFF confirming a session at page load and the page learning it is
 * signed in. The console uses it to fetch the code of the screen it is about to show, so that screen renders at once instead of
 * flashing a loading state. A visitor without a session never triggers it, and a failure or a slow answer never keeps anyone out.
 * It is read only after the BFF answers, so registering it after {@link bootstrapSession} has started still counts.
 */
export function warmBeforeSignedIn(next: ((session: Session) => Promise<void>) | undefined): void {
  warm = next;
}

function within(work: () => Promise<void>, ms: number): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms);
    const done = () => {
      clearTimeout(timer);
      resolve();
    };
    Promise.resolve().then(work).then(done, done);
  });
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
  if (current.expiresAt <= now) {
    finish("expired");
    queueMicrotask(notify);
    return undefined;
  }
  if (now - activityAt >= IDLE_TIMEOUT_MS) {
    finish("idle");
    hooks?.revoke();
    queueMicrotask(notify);
    return undefined;
  }
  return current;
}

export const peekSession = (): Session | undefined => current;

export const getEpoch = (): number => epoch;

export const getSignOutReason = (): SignOutReason | undefined => ended;

export function recordActivity(now: number = Date.now()): void {
  if (current) activityAt = now;
}

async function keepAlive(now: number): Promise<void> {
  if (!current || !hooks || activityAt <= keptAliveAt || now - keptAliveAt < KEEPALIVE_EVERY_MS) return;
  keptAliveAt = now;
  const answer = await hooks.probe();
  if (answer.kind === "none" && current) {
    finish("expired");
    notify();
  }
}

function arm(): void {
  if (ticker || typeof window === "undefined") return;
  ticker = setInterval(() => {
    void getSession();
    void keepAlive(Date.now());
  }, CHECK_EVERY_MS);
}

export function startSession(session: Session): void {
  const clean = asSession(session);
  if (!clean) return;
  current = clean;
  epoch++;
  activityAt = Date.now();
  keptAliveAt = activityAt;
  ended = undefined;
  rememberEnded(undefined);
  ready = true;
  arm();
  notify();
}

export function endSession(_storage?: Storage, reason: SignOutReason = "signed_out"): void {
  if (!current) return;
  finish(reason);
  notify();
}

export async function bootstrapSession(): Promise<void> {
  if (ready || !hooks) {
    ready = true;
    notify();
    return;
  }
  let answer: Probe = { kind: "unavailable" };
  try {
    answer = await hooks.probe();
  } catch {
    answer = { kind: "unavailable" };
  }
  const found = answer.kind === "session" ? answer.session : undefined;
  const before = warm;
  if (found && !current && before) await within(() => before(found), WARM_MAX_MS);
  if (found && !current) {
    current = found;
    epoch++;
    activityAt = Date.now();
    keptAliveAt = activityAt;
    ended = undefined;
    rememberEnded(undefined);
    arm();
  }
  ready = true;
  notify();
}

export const isSessionReady = (): boolean => ready;

if (typeof window !== "undefined") {
  for (const name of ACTIVITY_EVENTS) window.addEventListener(name, () => recordActivity(), { passive: true, capture: true });
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "visible") void getSession();
  });
  window.addEventListener("focus", () => void getSession());
}

export function useSession(): Session | undefined {
  return useSyncExternalStore(subscribeSession, () => getSession());
}

export function useSessionReady(): boolean {
  return useSyncExternalStore(subscribeSession, isSessionReady);
}

export function useLoginEpoch(): number {
  return useSyncExternalStore(subscribeSession, getEpoch);
}

export function useSignOutReason(): SignOutReason | undefined {
  useSession();
  return ended;
}
