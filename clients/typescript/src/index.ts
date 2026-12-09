import createClient from "openapi-fetch";
import type { paths as AccountsPaths } from "./generated/accounts.js";
import type { paths as AntifraudPaths } from "./generated/antifraud.js";
import type { paths as InventoryPaths } from "./generated/inventory.js";
import type { paths as InvoicesPaths } from "./generated/invoices.js";
import type { paths as NotificationsPaths } from "./generated/notifications.js";
import type { paths as OrdersPaths } from "./generated/orders.js";
import type { paths as PaymentsPaths } from "./generated/payments.js";
import type { paths as TransfersPaths } from "./generated/transfers.js";

export type * as Accounts from "./generated/accounts.js";
export type * as Antifraud from "./generated/antifraud.js";
export type * as Inventory from "./generated/inventory.js";
export type * as Invoices from "./generated/invoices.js";
export type * as Notifications from "./generated/notifications.js";
export type * as Orders from "./generated/orders.js";
export type * as Payments from "./generated/payments.js";
export type * as Transfers from "./generated/transfers.js";

export interface ServiceUrls {
  accounts: string;
  orders: string;
  inventory: string;
  payments: string;
  invoices: string;
  notifications: string;
  antifraud: string;
  transfers: string;
}

export const localUrls: ServiceUrls = {
  accounts: "http://localhost:5080",
  orders: "http://localhost:5081",
  inventory: "http://localhost:5082",
  payments: "http://localhost:5083",
  invoices: "http://localhost:5084",
  notifications: "http://localhost:5085",
  antifraud: "http://localhost:5086",
  transfers: "http://localhost:5087",
};

export function createLabClient(urls: Partial<ServiceUrls> = {}) {
  const u = { ...localUrls, ...urls };
  return {
    accounts: createClient<AccountsPaths>({ baseUrl: u.accounts }),
    orders: createClient<OrdersPaths>({ baseUrl: u.orders }),
    inventory: createClient<InventoryPaths>({ baseUrl: u.inventory }),
    payments: createClient<PaymentsPaths>({ baseUrl: u.payments }),
    invoices: createClient<InvoicesPaths>({ baseUrl: u.invoices }),
    notifications: createClient<NotificationsPaths>({ baseUrl: u.notifications }),
    antifraud: createClient<AntifraudPaths>({ baseUrl: u.antifraud }),
    transfers: createClient<TransfersPaths>({ baseUrl: u.transfers }),
  };
}

export type LabClient = ReturnType<typeof createLabClient>;

/** One key per user intent. Reuse it when retrying the same write, so a retry never repeats the effect. */
export const newIdempotencyKey = (): string => crypto.randomUUID();

/** Every error body is a problem document whose title is the stable code to branch on, for example account.insufficient_funds. */
export interface Problem {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export const errorCode = (error: unknown): string | undefined =>
  typeof error === "object" && error !== null ? ((error as Problem).title ?? undefined) : undefined;
