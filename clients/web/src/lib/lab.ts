import { createBffClient, openAccountStream, openTransferStream, type AccountChanged, type BffClient, type OpenStream, type TransferState } from "@lab/api-client";
import { safeHttpUrl } from "./security/urls";
import { requestGuard } from "./security/requestGuard";
import { asSession, bootstrapSession, configureSession, endSession, type Probe } from "./session";
import type { StreamEvents } from "./useStream";

export type AccountsApi = Pick<BffClient, "accounts">;
export type AuthApi = Pick<BffClient, "identity" | "bff">;
export type LedgerApi = Pick<BffClient, "ledger">;
export type TransfersApi = Pick<BffClient, "transfers">;
export type OrdersApi = Pick<BffClient, "orders" | "payments" | "invoices" | "notifications" | "antifraud" | "inventory">;
export type LabApi = BffClient;

const env = import.meta.env;

const origin = window.location.origin;

export const lab: BffClient = createBffClient({ origin, onSessionExpired: () => endSession(undefined, "expired") });

const guard = requestGuard({ allowedOrigins: [origin], strictIds: true, nonUuidIdPaths: ["/tenants/{id}/settings"] });
for (const client of Object.values(lab)) (client as unknown as { use(m: typeof guard): void }).use(guard);

async function probe(): Promise<Probe> {
  const result = await lab.bff.GET("/bff/session");
  if (result.response.status === 401) return { kind: "none" };
  const session = result.data ? asSession({ ...result.data, expiresAt: Date.parse(result.data.expiresAt) }) : undefined;
  return session ? { kind: "session", session } : { kind: "unavailable" };
}

configureSession({
  probe,
  revoke: () => void lab.bff.DELETE("/bff/session").catch(() => undefined),
});

void bootstrapSession();

export const jaegerUrl: string = safeHttpUrl(env.VITE_JAEGER_URL, "http://localhost:16687");

export const traceUrl = (correlationId: string): string =>
  `${jaegerUrl}/search?service=Lab.Accounts.Api&tags=${encodeURIComponent(
    JSON.stringify({ correlation_id: correlationId }),
  )}`;

export interface LabStreams {
  account(id: string, events: StreamEvents<AccountChanged>): OpenStream | undefined;
  transfer(id: string, events: StreamEvents<TransferState>): OpenStream | undefined;
}

const guarded = (base: string, resource: string, schemaPath: string, id: string): boolean =>
  guard.onRequest({ request: new Request(`${base}/${resource}/${encodeURIComponent(id)}/stream`), schemaPath, params: { path: { id } } }) === undefined;

const base = (service: string): string => `${origin}/api/${service}`;

const streamOptions = {
  credentials: "same-origin" as const,
  onUnauthorized: () => endSession(undefined, "expired"),
};

export const labStreams: LabStreams = {
  account: (id, events) =>
    guarded(base("accounts"), "accounts", "/accounts/{id}/stream", id)
      ? openAccountStream(base("accounts"), id, streamOptions, { onChange: events.onEvent, onOpen: events.onOpen, onRetry: events.onRetry })
      : undefined,
  transfer: (id, events) =>
    guarded(base("transfers"), "transfers", "/transfers/{id}/stream", id)
      ? openTransferStream(base("transfers"), id, streamOptions, { onState: events.onEvent, onOpen: events.onOpen, onRetry: events.onRetry })
      : undefined,
};
