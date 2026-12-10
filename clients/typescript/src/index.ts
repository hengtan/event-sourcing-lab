import createClient from "openapi-fetch";
import type { paths as AccountsPaths } from "./generated/accounts.js";
import type { paths as AntifraudPaths } from "./generated/antifraud.js";
import type { paths as IdentityPaths } from "./generated/identity.js";
import type { paths as InventoryPaths } from "./generated/inventory.js";
import type { paths as InvoicesPaths } from "./generated/invoices.js";
import type { paths as LedgerPaths } from "./generated/ledger.js";
import type { paths as NotificationsPaths } from "./generated/notifications.js";
import type { paths as OrdersPaths } from "./generated/orders.js";
import type { paths as PaymentsPaths } from "./generated/payments.js";
import type { paths as TransfersPaths } from "./generated/transfers.js";

export type * as Accounts from "./generated/accounts.js";
export type * as Antifraud from "./generated/antifraud.js";
export type * as Identity from "./generated/identity.js";
export type * as Inventory from "./generated/inventory.js";
export type * as Invoices from "./generated/invoices.js";
export type * as Ledger from "./generated/ledger.js";
export type * as Notifications from "./generated/notifications.js";
export type * as Orders from "./generated/orders.js";
export type * as Payments from "./generated/payments.js";
export type * as Transfers from "./generated/transfers.js";
export * from "./stream.js";

export interface ServiceUrls {
  accounts: string;
  identity: string;
  orders: string;
  inventory: string;
  payments: string;
  invoices: string;
  notifications: string;
  antifraud: string;
  transfers: string;
  ledger: string;
}

export const localUrls: ServiceUrls = {
  accounts: "http://localhost:5080",
  identity: "http://localhost:5088",
  orders: "http://localhost:5081",
  inventory: "http://localhost:5082",
  payments: "http://localhost:5083",
  invoices: "http://localhost:5084",
  notifications: "http://localhost:5085",
  antifraud: "http://localhost:5086",
  transfers: "http://localhost:5087",
  ledger: "http://localhost:5089",
};

export interface AuthOptions {
  /** Returns the access token of the signed in customer, or undefined when nobody is signed in. */
  token?: () => string | undefined;
  /** Called whenever a service answers 401, so the app can send the person back to sign in. */
  onUnauthorized?: () => void;
}

export function createLabClient(urls: Partial<ServiceUrls> = {}, auth: AuthOptions = {}) {
  const u = { ...localUrls, ...urls };
  const make = <P extends object>(baseUrl: string) => {
    const client = createClient<P>({ baseUrl });
    client.use({
      onRequest({ request }) {
        const token = auth.token?.();
        if (token && !request.headers.has("Authorization")) request.headers.set("Authorization", `Bearer ${token}`);
        return request;
      },
      onResponse({ response }) {
        if (response.status === 401) auth.onUnauthorized?.();
        return response;
      },
    });
    return client;
  };
  return {
    accounts: make<AccountsPaths>(u.accounts),
    identity: make<IdentityPaths>(u.identity),
    orders: make<OrdersPaths>(u.orders),
    inventory: make<InventoryPaths>(u.inventory),
    payments: make<PaymentsPaths>(u.payments),
    invoices: make<InvoicesPaths>(u.invoices),
    notifications: make<NotificationsPaths>(u.notifications),
    antifraud: make<AntifraudPaths>(u.antifraud),
    transfers: make<TransfersPaths>(u.transfers),
    ledger: make<LedgerPaths>(u.ledger),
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
