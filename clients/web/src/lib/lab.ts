import { createLabClient, type LabClient } from "@lab/api-client";

export type AccountsApi = Pick<LabClient, "accounts">;
export type TransfersApi = Pick<LabClient, "transfers">;
export type OrdersApi = Pick<LabClient, "orders" | "payments" | "invoices" | "notifications" | "antifraud" | "inventory">;
export type LabApi = LabClient;

const env = import.meta.env;

export const lab: LabClient = createLabClient(
  env.VITE_ACCOUNTS_URL ? { accounts: env.VITE_ACCOUNTS_URL } : {},
);

export const traceUrl = (correlationId: string): string =>
  `${jaegerUrl}/search?service=Lab.Accounts.Api&tags=${encodeURIComponent(
    JSON.stringify({ correlation_id: correlationId }),
  )}`;

export const jaegerUrl: string = env.VITE_JAEGER_URL ?? "http://localhost:16687";
