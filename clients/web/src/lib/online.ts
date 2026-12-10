import { useSyncExternalStore } from "react";

const listeners = new Set<() => void>();
let fresh = Date.now();

const emit = () => listeners.forEach((l) => l());

const subscribe = (listener: () => void): (() => void) => {
  listeners.add(listener);
  if (typeof window === "undefined") return () => listeners.delete(listener);
  window.addEventListener("online", listener);
  window.addEventListener("offline", listener);
  return () => {
    listeners.delete(listener);
    window.removeEventListener("online", listener);
    window.removeEventListener("offline", listener);
  };
};

export const isOnline = (): boolean => (typeof navigator === "undefined" ? true : navigator.onLine !== false);

export function markFresh(at: number = Date.now()): void {
  if (!isOnline()) return;
  fresh = at;
  emit();
}

export const lastFresh = (): number => fresh;

export function useOnline(): boolean {
  return useSyncExternalStore(subscribe, isOnline, () => true);
}

export function useLastFresh(): number {
  return useSyncExternalStore(subscribe, lastFresh, lastFresh);
}
