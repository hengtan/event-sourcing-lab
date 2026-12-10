import { isSafeSegment, isUuid } from "./security/ids";
import { sanitizeKnownAccounts } from "./security/knownAccounts";
import { getSession } from "./session";

const BASE_KEY = "lab.accounts";
const key = (): string => `${BASE_KEY}.${getSession()?.customerId ?? "anonymous"}`;

export interface KnownAccount {
  id: string;
  openedAt: string;
}

function read(storage: Storage): KnownAccount[] {
  try {
    return sanitizeKnownAccounts(JSON.parse(storage.getItem(key()) ?? "[]"));
  } catch {
    return [];
  }
}

export function knownAccounts(storage: Storage = localStorage): KnownAccount[] {
  return read(storage);
}

export function rememberAccount(id: string, storage: Storage = localStorage): KnownAccount[] {
  if (!isSafeSegment(id)) return read(storage);
  const rest = read(storage).filter((a) => a.id !== id);
  const next = [{ id, openedAt: new Date().toISOString() }, ...rest].slice(0, 12);
  storage.setItem(key(), JSON.stringify(next));
  return next;
}

export function forgetAccount(id: string, storage: Storage = localStorage): KnownAccount[] {
  const next = read(storage).filter((a) => a.id !== id);
  storage.setItem(key(), JSON.stringify(next));
  return next;
}

const CUSTOMER_KEY = "lab.customer";

export function customerId(storage: Storage = localStorage): string {
  const signedIn = getSession()?.customerId;
  if (signedIn) return signedIn;
  const saved = storage.getItem(CUSTOMER_KEY);
  if (isUuid(saved)) return saved;
  const created = crypto.randomUUID();
  storage.setItem(CUSTOMER_KEY, created);
  return created;
}

const ORDER_KEY = "lab.lastOrder";

export function lastOrder(storage: Storage = localStorage): string {
  const saved = storage.getItem(ORDER_KEY);
  return isUuid(saved) ? saved : "";
}

export function rememberOrder(id: string, storage: Storage = localStorage): void {
  storage.setItem(ORDER_KEY, id);
}
