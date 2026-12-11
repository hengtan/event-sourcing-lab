import { vi } from "vitest";
import type { AccountsApi, AuthApi, LabApi, LedgerApi, OrdersApi, TransfersApi } from "../lib/lab";
import type { OpsItem } from "../features/operations/model";
import type { OrderView, Reactions } from "../features/order/model";
import type { TransferView } from "../features/transfer/model";

const found = <T,>(data: T) => ({ data, error: undefined, response: new Response() });
const missing = (title: string) => ({ data: undefined, error: { title, status: 404 }, response: new Response() });

export const completedHistory = ["debit-source:done", "credit-destination:done", "notify-participants:done", "completed"];
export const compensatedHistory = ["debit-source:done", "credit-destination:failed", "debit-source:compensated", "compensated"];

export const transfer = (status: string, history: string[], failureReason: string | null = null, transferId = "t-1", extra: Partial<TransferView> = {}): TransferView => ({ transferId, status, history, failureReason, ...extra });

function sequence<T>(items: readonly T[]) {
  let index = 0;
  return () => items[Math.min(index++, items.length - 1)] as T;
}

export function fakeTransfers(reads: readonly TransferView[], options: { failFirstPost?: boolean } = {}) {
  const next = sequence(reads);
  const keys: string[] = [];
  let posts = 0;
  const GET = vi.fn(async () => found(next()));
  const POST = vi.fn(async (_path: string, init: { params: { header: { "Idempotency-Key": string } } }) => {
    keys.push(init.params.header["Idempotency-Key"]);
    posts++;
    if (options.failFirstPost && posts === 1) return { data: undefined, error: { title: "idempotency.in_progress", status: 409 }, response: new Response() };
    return found({ transferId: "t-1", status: "Running", failureReason: null, history: [] });
  });
  return { api: { transfers: { GET, POST } } as unknown as TransfersApi, GET, POST, keys };
}

export interface OrderScene {
  order: OrderView;
  reactions: Partial<Reactions>;
}

export const completedScene: OrderScene = {
  order: { orderId: "o-1", status: "Completed", reason: null, total: 49.9 },
  reactions: {
    payment: { status: "Approved", amount: 49.9, reason: null },
    invoice: { number: "NF-300468D7", amount: 49.9 },
    notifications: [{ kind: "order.completed", body: "Your order is confirmed. Invoice NF-300468D7." }],
  },
};

export const cancelledScene: OrderScene = {
  order: { orderId: "o-1", status: "Cancelled", reason: "out_of_stock:SKU-1", total: 49.9 },
  reactions: { notifications: [{ kind: "order.cancelled", body: "Your order was cancelled (out_of_stock:SKU-1). Nothing was charged." }] },
};

export const pendingScene: OrderScene = { order: { orderId: "o-1", status: "Pending", reason: null, total: 49.9 }, reactions: {} };

export function fakeOrders(scenes: readonly OrderScene[]) {
  const next = sequence(scenes);
  let current = scenes[0] as OrderScene;
  const ORDER = vi.fn(async () => {
    current = next();
    return found(current.order);
  });
  const view = <T,>(pick: (r: Partial<Reactions>) => T | undefined, title: string) =>
    vi.fn(async () => {
      const data = pick(current.reactions);
      return data === undefined ? missing(title) : found(data);
    });
  const POST = vi.fn(async () => found({ orderId: "o-1", status: "Pending", reason: null, total: 49.9 }));
  const PUT = vi.fn(async (_path: string, init: { params: { path: { sku: string } } }) => found({ sku: init.params.path.sku, available: 10 }));
  const api = {
    orders: { GET: ORDER, POST },
    payments: { GET: view((r) => r.payment, "payment.not_found") },
    antifraud: { GET: view((r) => r.flag, "fraud_flag.not_found") },
    invoices: { GET: view((r) => r.invoice, "invoice.not_found") },
    notifications: { GET: vi.fn(async () => found(current.reactions.notifications ?? [])) },
    inventory: { PUT },
  } as unknown as OrdersApi;
  return { api, ORDER, POST, PUT };
}

export function fakeLab(parts: { account?: boolean; transfer?: boolean; order?: boolean }): LabApi {
  const hit = (on?: boolean) => ({ GET: vi.fn(async () => (on ? found({ id: "x" }) : missing("aggregate.not_found"))) });
  return { accounts: hit(parts.account), transfers: hit(parts.transfer), orders: hit(parts.order) } as unknown as LabApi;
}

export function fakeStock(initial = 10) {
  let available = initial;
  const GET = vi.fn(async (_path: string, init: { params: { path: { sku: string } } }) => found({ sku: init.params.path.sku, available }));
  const PUT = vi.fn(async (_path: string, init: { params: { path: { sku: string } }; body: { available: number } }) => {
    available = init.body.available;
    return found({ sku: init.params.path.sku, available });
  });
  return { api: { inventory: { GET, PUT } } as unknown as OrdersApi, GET, PUT };
}

export function fakePrivacy() {
  let erased = false;
  const email = "cliente@example.com";
  const ORDER = vi.fn(async () => found(completedScene.order));
  const DELETE = vi.fn(async (_path: string, init: { params: { path: { customerId: string } } }) => {
    void init;
    erased = true;
    return { data: undefined, error: undefined, response: new Response(null, { status: 204 }) };
  });
  const api = {
    orders: { GET: ORDER, DELETE },
    payments: { GET: vi.fn(async () => found(completedScene.reactions.payment)) },
    antifraud: { GET: vi.fn(async () => missing("fraud_flag.not_found")) },
    invoices: { GET: vi.fn(async () => found(completedScene.reactions.invoice)) },
    notifications: { GET: vi.fn(async () => found([{ kind: "order.completed", body: "Your order is confirmed.", recipient: erased ? "[erased]" : email }])) },
  } as unknown as OrdersApi;
  return { api, DELETE, email };
}

export function fakeWorkshop(status: number, error?: unknown) {
  const POST = vi.fn(async (_path: string, init: { params: { header: { "X-Admin-Key": string } } }) => {
    void init;
    return { data: undefined, error, response: new Response(null, { status }) };
  });
  return { api: { accounts: { POST } } as unknown as AccountsApi, POST };
}

export function fakeIdentity(options: { totpEnabled?: boolean; validCode?: string } = {}) {
  const users = new Map<string, string>();
  const pending = new Set<string>();
  const mailbox = new Map<string, string>();
  const resent: string[] = [];
  let issued = 0;
  const validCode = options.validCode ?? "123456";
  let enabled = options.totpEnabled ?? false;
  if (enabled) users.set("ana@example.com", "uma senha bem longa");
  const failure = (title: string, status: number) => ({ data: undefined, error: { title, status }, response: new Response(null, { status }) });
  const POST = vi.fn(async (path: string, init?: { body?: { email?: string; password?: string; totpCode?: string; code?: string; token?: string } }) => {
    const body = init?.body ?? {};
    if (path === "/customers") {
      if ((body.password ?? "").length < 12) return failure("identity.weak_password", 400);
      if (!users.has(body.email ?? "")) {
        users.set(body.email ?? "", body.password ?? "");
        pending.add(body.email ?? "");
        mailbox.set(body.email ?? "", `token-${++issued}`);
      }
      return found({ status: "accepted" });
    }
    if (path === "/customers/confirm") {
      const owner = [...mailbox].find(([, token]) => token === body.token)?.[0];
      if (!owner) return failure("identity.invalid_confirmation_token", 400);
      mailbox.delete(owner);
      pending.delete(owner);
      return { data: undefined, error: undefined, response: new Response(null, { status: 204 }) };
    }
    if (path === "/customers/confirmation") {
      resent.push(body.email ?? "");
      if (resent.filter((e) => e === body.email).length > 2) return failure("identity.confirmation_rate_limited", 429);
      return found({ status: "accepted" });
    }
    if (path === "/bff/session") {
      if (users.get(body.email ?? "") !== body.password || pending.has(body.email ?? "")) return failure("identity.invalid_credentials", 401);
      if (enabled && !body.totpCode) return failure("identity.totp_required", 401);
      if (enabled && body.totpCode !== validCode) return failure("identity.invalid_credentials", 401);
      return found({ customerId: "c-1", tenantId: "default", email: body.email, roles: ["customer"], expiresAt: new Date(Date.now() + 8 * 3_600_000).toISOString() });
    }
    if (path === "/me/totp") return found({ secret: "JBSWY3DPEHPK3PXP", otpauthUri: "otpauth://totp/Lab:ana?secret=JBSWY3DPEHPK3PXP" });
    if (body.code === validCode) {
      enabled = true;
      return { data: undefined, error: undefined, response: new Response(null, { status: 204 }) };
    }
    return failure("identity.totp_invalid", 400);
  });
  const GET = vi.fn(async () => found({ customerId: "c-1", email: "ana@example.com", totpEnabled: enabled }));
  const DELETE = vi.fn(async () => ({ data: undefined, error: undefined, response: new Response(null, { status: 204 }) }));
  return { api: { identity: { GET, POST }, bff: { GET, POST, DELETE } } as unknown as AuthApi, GET, POST, DELETE, mailbox, resent };
}

const problem = (code: string, status: number) => ({ data: undefined, error: { title: code, status }, response: new Response(null, { status }) });

export function opsItem(partial: Partial<OpsItem> & { subject: string }): OpsItem {
  const now = Date.now();
  return {
    id: `id-${partial.subject}`, kind: "StatusMismatch", detail: "The bank settled this payout, but the book does not show it as settled.",
    openedAt: new Date(now - 3_600_000).toISOString(), dueAt: new Date(now + 3 * 3_600_000 + 30_000).toISOString(),
    owner: null, status: "Open", resolution: null, resolvedAt: null, overdue: false,
    history: [{ at: new Date(now - 3_600_000).toISOString(), actor: "system", action: "opened", note: null }],
    ...partial,
  };
}

export function fakeOps(initial: OpsItem[] = [], reconcileFinds: OpsItem[] = []) {
  const items = [...initial];
  const summary = () => ({
    open: items.filter((i) => i.status === "Open").length,
    inProgress: items.filter((i) => i.status === "InProgress").length,
    overdue: items.filter((i) => i.overdue).length,
    resolved: items.filter((i) => i.status === "Resolved").length,
    resolvedInTime: items.filter((i) => i.status === "Resolved").length,
  });
  const GET = vi.fn(async (path: string, init?: { params?: { query?: { status?: string } } }) => {
    if (path === "/ops/summary") return found(summary());
    const status = init?.params?.query?.status;
    return found(items.filter((i) => !status || i.status === status));
  });
  const POST = vi.fn(async (path: string, init: { params?: { path?: { id: string } }; body: { owner?: string; resolution?: string; currency?: string } }) => {
    if (path === "/ops/reconciliations") {
      items.push(...reconcileFinds);
      return found({ tenantId: "uk", currency: init.body.currency, bankLines: 4, bookLines: 3, opened: reconcileFinds.length, autoResolved: 0, at: new Date().toISOString(), divergences: [] });
    }
    const item = items.find((i) => i.id === init.params?.path?.id);
    if (!item) return problem("ops.not_found", 404);
    if (path.endsWith("/assign")) {
      item.owner = init.body.owner;
      item.status = "InProgress";
      item.history.push({ at: new Date().toISOString(), actor: init.body.owner ?? "", action: "assigned", note: init.body.owner });
      return found(item);
    }
    if (!item.owner) return problem("ops.needs_owner", 422);
    if (!init.body.resolution?.trim()) return problem("ops.resolution_required", 400);
    item.status = "Resolved";
    item.resolution = init.body.resolution;
    item.resolvedAt = new Date().toISOString();
    item.overdue = false;
    item.history.push({ at: item.resolvedAt, actor: item.owner, action: "resolved", note: init.body.resolution });
    return found(item);
  });
  return { api: { ledger: { GET, POST } } as unknown as LedgerApi, GET, POST, items };
}
