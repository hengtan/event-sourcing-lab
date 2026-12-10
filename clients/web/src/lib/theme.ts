import { useSyncExternalStore } from "react";

export type Theme = "auto" | "light" | "dark";

export const THEME_KEY = "lab.theme";
export const themes: readonly Theme[] = ["auto", "light", "dark"];

const listeners = new Set<() => void>();

const isTheme = (value: unknown): value is Theme => value === "auto" || value === "light" || value === "dark";

export function readTheme(storage: Pick<Storage, "getItem"> = localStorage): Theme {
  try {
    const saved = storage.getItem(THEME_KEY);
    return isTheme(saved) ? saved : "auto";
  } catch {
    return "auto";
  }
}

let current: Theme = typeof localStorage === "undefined" ? "auto" : readTheme();

export function applyTheme(theme: Theme = current, root: HTMLElement = document.documentElement): void {
  if (theme === "auto") root.removeAttribute("data-theme");
  else root.setAttribute("data-theme", theme);
}

export const getTheme = (): Theme => current;

export function setTheme(next: Theme, storage: Pick<Storage, "setItem" | "removeItem"> = localStorage): void {
  if (!isTheme(next)) return;
  current = next;
  try {
    if (next === "auto") storage.removeItem(THEME_KEY);
    else storage.setItem(THEME_KEY, next);
  } catch {
    return;
  } finally {
    applyTheme(next);
    listeners.forEach((l) => l());
  }
}

export function useTheme(): Theme {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    () => current,
  );
}
