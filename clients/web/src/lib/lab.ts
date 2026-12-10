import { createLabClient, type LabClient } from "@lab/api-client";

export type AccountsApi = Pick<LabClient, "accounts">;

const env = import.meta.env;

export const lab: AccountsApi = createLabClient(
  env.VITE_ACCOUNTS_URL ? { accounts: env.VITE_ACCOUNTS_URL } : {},
);

export const traceUrl = (correlationId: string): string =>
  `${env.VITE_JAEGER_URL ?? "http://localhost:16687"}/search?service=Lab.Accounts.Api&tags=${encodeURIComponent(
    JSON.stringify({ correlation_id: correlationId }),
  )}`;
