import { Activity, ArrowLeftRight, Boxes, KeyRound, ShieldCheck, ShoppingBag, SlidersHorizontal, Wallet, Waypoints, type LucideIcon } from "lucide-react";
import type { Key } from "../lib/i18n";

export interface NavItem {
  page: "home" | "transfers" | "orders" | "security" | "operations" | "stock" | "privacy" | "workshop";
  href: string;
  label: Key;
  icon: LucideIcon;
}

export const money: NavItem[] = [
  { page: "home", href: "#/", label: "nav.accounts", icon: Wallet },
  { page: "transfers", href: "#/transfers", label: "nav.transfers", icon: ArrowLeftRight },
];
export const commerce: NavItem[] = [{ page: "orders", href: "#/orders", label: "nav.orders", icon: ShoppingBag }];
export const account: NavItem[] = [{ page: "security", href: "#/security", label: "nav.security", icon: KeyRound }];
export const operations: NavItem[] = [{ page: "operations", href: "#/operations", label: "nav.operations", icon: Activity }];
export const engineering: NavItem[] = [
  { page: "stock", href: "#/stock", label: "nav.stock", icon: Boxes },
  { page: "privacy", href: "#/privacy", label: "nav.privacy", icon: ShieldCheck },
  { page: "workshop", href: "#/workshop", label: "nav.workshop", icon: SlidersHorizontal },
];
export const TracesIcon = Waypoints;
