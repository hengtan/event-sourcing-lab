import { useSyncExternalStore } from "react";
import { en } from "./locales/en";
import { pt, type Key } from "./locales/pt";

export type Locale = "pt-BR" | "en";
export const locales: readonly { value: Locale; label: string }[] = [
  { value: "pt-BR", label: "PT" },
  { value: "en", label: "EN" },
];

const STORAGE_KEY = "lab.locale";
const dictionaries: Record<Locale, Record<Key, string>> = { "pt-BR": pt, en };
const listeners = new Set<() => void>();

const isLocale = (value: unknown): value is Locale => value === "pt-BR" || value === "en";

function initial(): Locale {
  try {
    const saved = localStorage.getItem(STORAGE_KEY);
    if (isLocale(saved)) return saved;
  } catch {
    return "en";
  }
  return (navigator.language || "en").toLowerCase().startsWith("pt") ? "pt-BR" : "en";
}

let current: Locale = initial();

const apply = () => {
  document.documentElement.lang = current === "pt-BR" ? "pt-BR" : "en";
};
apply();

export const getLocale = (): Locale => current;

export function setLocale(next: Locale): void {
  if (next === current) return;
  current = next;
  try {
    localStorage.setItem(STORAGE_KEY, next);
  } catch {
    // preference only lives in memory when storage is unavailable
  }
  apply();
  listeners.forEach((l) => l());
}

export function useLocale(): Locale {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    () => current,
  );
}

export function t(key: Key, vars?: Record<string, string | number>): string {
  const text = dictionaries[current][key];
  return vars ? text.replace(/\{(\w+)\}/g, (_, name: string) => String(vars[name] ?? `{${name}}`)) : text;
}

export const intlLocale = (currency?: string): string => (current === "pt-BR" ? "pt-BR" : currency === "GBP" ? "en-GB" : "en-US");

export type { Key };
export const dictionary = dictionaries;
