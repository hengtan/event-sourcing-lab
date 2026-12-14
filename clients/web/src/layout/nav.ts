import { Activity, ArrowLeftRight, BarChart3, Boxes, KeyRound, ShieldCheck, ShoppingBag, SlidersHorizontal, Wallet, Waypoints, type LucideIcon } from "lucide-react";
import type { Key } from "../lib/i18n";

export interface NavItem {
  page: "home" | "transfers" | "orders" | "security" | "operations" | "analytics" | "stock" | "privacy" | "workshop";
  href: string;
  label: Key;
  icon: LucideIcon;
}

export const money: NavItem[] = [
  { page: "home", href: "#/", label: "nav.accounts", icon: Wallet },
  { page: "transfers", href: "#/transfers", label: "nav.transfers", icon: ArrowLeftRight },
];
const commerceOn = import.meta.env.VITE_LAB_COMMERCE !== "off";
export const commerce: NavItem[] = commerceOn ? [{ page: "orders", href: "#/orders", label: "nav.orders", icon: ShoppingBag }] : [];
export const account: NavItem[] = [{ page: "security", href: "#/security", label: "nav.security", icon: KeyRound }];
export const operations: NavItem[] = [{ page: "operations", href: "#/operations", label: "nav.operations", icon: Activity }];
export const tenantAdmin: NavItem[] = [{ page: "analytics", href: "#/analytics", label: "nav.analytics", icon: BarChart3 }];
export const engineering: NavItem[] = [
  ...(commerceOn ? [{ page: "stock", href: "#/stock", label: "nav.stock", icon: Boxes } as NavItem, { page: "privacy", href: "#/privacy", label: "nav.privacy", icon: ShieldCheck } as NavItem] : []),
  { page: "workshop", href: "#/workshop", label: "nav.workshop", icon: SlidersHorizontal },
];
export const TracesIcon = Waypoints;
