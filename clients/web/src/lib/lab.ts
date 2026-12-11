import { createLabClient, localUrls, openAccountStream, openTransferStream, type AccountChanged, type LabClient, type OpenStream, type ServiceUrls, type TransferState } from "@lab/api-client";
import { originOf, resolveServiceUrls, safeHttpUrl } from "./security/urls";
import { requestGuard } from "./security/requestGuard";
import { createRenewer, type Exchange } from "./renewal";
import { endSession, getToken, onTokenRotated, type Session } from "./session";
import type { StreamEvents } from "./useStream";

export type AccountsApi = Pick<LabClient, "accounts">;
export type AuthApi = Pick<LabClient, "identity">;
export type LedgerApi = Pick<LabClient, "ledger">;
export type TransfersApi = Pick<LabClient, "transfers">;
export type OrdersApi = Pick<LabClient, "orders" | "payments" | "invoices" | "notifications" | "antifraud" | "inventory">;
export type LabApi = LabClient;

const env = import.meta.env;

const urls: ServiceUrls = resolveServiceUrls(localUrls, env);

export const lab: LabClient = createLabClient(urls, {
  token: getToken,
  onUnauthorized: () => endSession(undefined, "unauthorized"),
  refresh: (rejected) => renewer.renew(rejected),
});

async function exchange(refreshToken: string): Promise<Exchange> {
  const result = await lab.identity.POST("/sessions/refresh", { body: { refreshToken } });
  if (result.data) return { kind: "renewed", token: result.data.accessToken, refreshToken: result.data.refreshToken, expiresInSeconds: result.data.expiresInSeconds };
  return result.response.status === 401 ? { kind: "rejected" } : { kind: "unavailable" };
}

function revokeEnded(ended: Session): void {
  void lab.identity
    .DELETE("/sessions/current", { params: { header: {} }, headers: { Authorization: `Bearer ${ended.token}` }, body: { refreshToken: ended.refreshToken } })
    .catch(() => undefined);
}

export const renewer = createRenewer(exchange, revokeEnded);

const guard = requestGuard({ allowedOrigins: Object.values(urls).map(originOf), strictIds: true, nonUuidIdPaths: ["/tenants/{id}/settings"] });
for (const client of Object.values(lab)) (client as unknown as { use(m: typeof guard): void }).use(guard);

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

const streamOptions = {
  token: getToken,
  onUnauthorized: () => endSession(undefined, "unauthorized"),
  refresh: (rejected: string) => renewer.renew(rejected),
  onTokenChange: onTokenRotated,
};

export const labStreams: LabStreams = {
  account: (id, events) =>
    guarded(urls.accounts, "accounts", "/accounts/{id}/stream", id)
      ? openAccountStream(urls.accounts, id, streamOptions, { onChange: events.onEvent, onOpen: events.onOpen, onRetry: events.onRetry })
      : undefined,
  transfer: (id, events) =>
    guarded(urls.transfers, "transfers", "/transfers/{id}/stream", id)
      ? openTransferStream(urls.transfers, id, streamOptions, { onState: events.onEvent, onOpen: events.onOpen, onRetry: events.onRetry })
      : undefined,
};
