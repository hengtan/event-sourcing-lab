import { createLabClient, localUrls, type LabClient, type ServiceUrls } from "@lab/api-client";
import { originOf, resolveServiceUrls, safeHttpUrl } from "./security/urls";
import { requestGuard } from "./security/requestGuard";
import { endSession, getToken } from "./session";

export type AccountsApi = Pick<LabClient, "accounts">;
export type AuthApi = Pick<LabClient, "identity">;
export type LedgerApi = Pick<LabClient, "ledger">;
export type TransfersApi = Pick<LabClient, "transfers">;
export type OrdersApi = Pick<LabClient, "orders" | "payments" | "invoices" | "notifications" | "antifraud" | "inventory">;
export type LabApi = LabClient;

const env = import.meta.env;

const urls: ServiceUrls = resolveServiceUrls(localUrls, env);

export const lab: LabClient = createLabClient(urls, { token: getToken, onUnauthorized: () => endSession(undefined, "unauthorized") });

const guard = requestGuard({ allowedOrigins: Object.values(urls).map(originOf), nonUuidIdPaths: ["/tenants/{id}/settings"] });
for (const client of Object.values(lab)) (client as unknown as { use(m: typeof guard): void }).use(guard);

export const jaegerUrl: string = safeHttpUrl(env.VITE_JAEGER_URL, "http://localhost:16687");

export const traceUrl = (correlationId: string): string =>
  `${jaegerUrl}/search?service=Lab.Accounts.Api&tags=${encodeURIComponent(
    JSON.stringify({ correlation_id: correlationId }),
  )}`;
