import { useSyncExternalStore } from "react";
import { getSession } from "./session";

export interface Claims {
  roles: string[];
  tenant?: string;
}

export function claimsOf(token: string | undefined): Claims {
  if (!token) return { roles: [] };
  try {
    const payload = token.split(".")[1] ?? "";
    const json = atob(payload.replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(payload.length / 4) * 4, "="));
    const parsed = JSON.parse(json) as { role?: string | string[]; tenant?: string };
    const roles = Array.isArray(parsed.role) ? parsed.role : parsed.role ? [parsed.role] : [];
    return { roles, tenant: typeof parsed.tenant === "string" ? parsed.tenant : undefined };
  } catch {
    return { roles: [] };
  }
}

export const isStaff = (claims: Claims): boolean => claims.roles.includes("operator") || claims.roles.includes("admin");

const tenantCurrencies: Record<string, string> = { uk: "GBP", us: "USD", br: "BRL", default: "BRL" };

export const currencyOf = (tenant: string | undefined): string => tenantCurrencies[tenant ?? "default"] ?? "BRL";

export const tenantCurrency = (): string => currencyOf(claimsOf(getSession()?.token).tenant);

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
    // kept only for this load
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
  return engineering || isStaff(claimsOf(getSession()?.token));
}
