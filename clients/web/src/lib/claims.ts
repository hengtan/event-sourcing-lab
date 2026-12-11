import { useSyncExternalStore } from "react";
import { getSession, type Session } from "./session";

export interface Claims {
  roles: readonly string[];
  tenant?: string;
}

export const claimsOf = (session: Session | undefined): Claims => (session ? { roles: session.roles, tenant: session.tenantId } : { roles: [] });

export const isStaff = (claims: Claims): boolean => claims.roles.includes("operator") || claims.roles.includes("admin");

const tenantCurrencies: Record<string, string> = { uk: "GBP", us: "USD", br: "BRL", default: "BRL" };

export const currencyOf = (tenant: string | undefined): string => tenantCurrencies[tenant ?? "default"] ?? "BRL";

export const tenantCurrency = (): string => currencyOf(claimsOf(getSession()).tenant);

const KEY = "lab.engineering";
const listeners = new Set<() => void>();

export const engineeringShown = (): boolean => {
  try {
    return localStorage.getItem(KEY) === "1";
  } catch {
    return false;
  }
};

export function setEngineeringShown(on: boolean): void {
  try {
    localStorage.setItem(KEY, on ? "1" : "0");
  } catch {
  }
  listeners.forEach((l) => l());
}

export function useEngineeringShown(): boolean {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    engineeringShown,
  );
}

export function useDetailsShown(): boolean {
  const engineering = useEngineeringShown();
  return engineering || isStaff(claimsOf(getSession()));
}
