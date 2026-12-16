import createClient from "openapi-fetch";
import type { components as BffComponents, paths as BffPaths } from "./generated/bff.js";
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
export type * as Bff from "./generated/bff.js";
export type * as Antifraud from "./generated/antifraud.js";
export type * as Identity from "./generated/identity.js";
export type * as Inventory from "./generated/inventory.js";
export type * as Invoices from "./generated/invoices.js";
export type * as Ledger from "./generated/ledger.js";
export type * as Notifications from "./generated/notifications.js";
export type * as Orders from "./generated/orders.js";
export type * as Payments from "./generated/payments.js";
export type * as Transfers from "./generated/transfers.js";
export * from "./error-codes.js";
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
  /**
   * Tries to renew the session after a 401. Gets the access token the rejected request carried, so a renewal that already happened is not repeated.
   * True means a new token is ready: the request is sent once more with it, and a second 401 goes to onUnauthorized. The session routes never trigger it, and a 401 from the refresh route itself is left for the caller to read.
   */
  refresh?: (rejectedToken: string) => Promise<boolean>;
}

const isSessionRoute = (request: Request): boolean => new URL(request.url).pathname.startsWith("/sessions");

const isRefreshRoute = (request: Request): boolean => request.method === "POST" && new URL(request.url).pathname === "/sessions/refresh";

export function createLabClient(urls: Partial<ServiceUrls> = {}, auth: AuthOptions = {}) {
  const u = { ...localUrls, ...urls };
  const make = <P extends object>(baseUrl: string) => {
    const client = createClient<P>({ baseUrl });
    const spare = new WeakMap<Request, { copy: Request; token: string }>();
    client.use({
      onRequest({ request }) {
        const token = auth.token?.();
        if (token && !request.headers.has("Authorization")) {
          request.headers.set("Authorization", `Bearer ${token}`);
          if (auth.refresh && !isSessionRoute(request)) spare.set(request, { copy: request.clone(), token });
        }
        return request;
      },
      async onResponse({ request, response, options }) {
        if (response.status !== 401 || isRefreshRoute(request)) return response;
        const kept = spare.get(request);
        spare.delete(request);
        if (kept && (await auth.refresh?.(kept.token))) {
          const fresh = auth.token?.();
          if (fresh) {
            kept.copy.headers.set("Authorization", `Bearer ${fresh}`);
            const again = await options.fetch(kept.copy);
            if (again.status === 401) auth.onUnauthorized?.();
            return again;
          }
        }
        auth.onUnauthorized?.();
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

export const bffCsrfHeader = "X-Lab-Csrf";

export const sessionExpiredCode = "session.expired";

export type BffSession = BffComponents["schemas"]["BffSessionResponse"];

export interface BffOptions {
  /** Origin that serves both the page and the BFF, for example https://app.example.com. Defaults to the page origin in a browser. */
  origin?: string;
  /** Replaces fetch, for tests or for a runtime that keeps its own cookie jar. */
  fetch?: typeof fetch;
  /** Headers added to every request, for example an Origin when no browser sets it. */
  headers?: Record<string, string>;
  /** Called when the BFF answers 401 session.expired, which means the cookie no longer maps to a session and the person must sign in again. */
  onSessionExpired?: () => void;
}

const unsafe = (method: string): boolean => !["GET", "HEAD", "OPTIONS"].includes(method.toUpperCase());

const pageOrigin = (): string => (typeof location === "undefined" ? "" : location.origin);

const isSessionExpired = async (response: Response): Promise<boolean> => {
  if (response.status !== 401) return false;
  try {
    return errorCode(await response.clone().json()) === sessionExpiredCode;
  } catch {
    return false;
  }
};

/**
 * Client for a browser that talks to the BFF instead of to the services. The session lives in an HttpOnly cookie the script cannot read, so there is no token to pass or renew:
 * paths are the service paths under /api/{service}, the cookie rides along on its own, and every unsafe method carries the X-Lab-Csrf header the BFF requires.
 */
export function createBffClient(options: BffOptions = {}) {
  const origin = (options.origin ?? pageOrigin()).replace(/\/+$/, "");
  const make = <P extends object>(service: string) => {
    const client = createClient<P>({
      baseUrl: `${origin}/api/${service}`,
      credentials: "same-origin",
      ...(options.fetch ? { fetch: options.fetch as never } : {}),
    });
    client.use({
      onRequest({ request }) {
        for (const [name, value] of Object.entries(options.headers ?? {})) request.headers.set(name, value);
        if (unsafe(request.method)) request.headers.set(bffCsrfHeader, "1");
        return request;
      },
      async onResponse({ response }) {
        if (await isSessionExpired(response)) options.onSessionExpired?.();
        return response;
      },
    });
    return client;
  };
  const bff = createClient<BffPaths>({
    baseUrl: origin,
    credentials: "same-origin",
    ...(options.fetch ? { fetch: options.fetch as never } : {}),
  });
  bff.use({
    onRequest({ request }) {
      for (const [name, value] of Object.entries(options.headers ?? {})) request.headers.set(name, value);
      if (unsafe(request.method)) request.headers.set(bffCsrfHeader, "1");
      return request;
    },
  });
  return {
    bff,
    accounts: make<AccountsPaths>("accounts"),
    identity: make<IdentityPaths>("identity"),
    orders: make<OrdersPaths>("orders"),
    inventory: make<InventoryPaths>("inventory"),
    payments: make<PaymentsPaths>("payments"),
    invoices: make<InvoicesPaths>("invoices"),
    notifications: make<NotificationsPaths>("notifications"),
    antifraud: make<AntifraudPaths>("antifraud"),
    transfers: make<TransfersPaths>("transfers"),
    ledger: make<LedgerPaths>("ledger"),
  };
}

export type BffClient = ReturnType<typeof createBffClient>;
