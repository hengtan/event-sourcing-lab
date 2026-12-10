import { vi } from "vitest";
import type { AccountsApi, AuthApi, LabApi, OrdersApi, TransfersApi } from "../lib/lab";
import type { OrderView, Reactions } from "../features/order/model";
import type { TransferView } from "../features/transfer/model";

const found = <T,>(data: T) => ({ data, error: undefined, response: new Response() });
const missing = (title: string) => ({ data: undefined, error: { title, status: 404 }, response: new Response() });

export const completedHistory = ["debit-source:done", "credit-destination:done", "notify-participants:done", "completed"];
export const compensatedHistory = ["debit-source:done", "credit-destination:failed", "debit-source:compensated", "compensated"];

export const transfer = (status: string, history: string[], failureReason: string | null = null, transferId = "t-1"): TransferView => ({ transferId, status, history, failureReason });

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
  const validCode = options.validCode ?? "123456";
  let enabled = options.totpEnabled ?? false;
  if (enabled) users.set("ana@example.com", "uma senha bem longa");
  const failure = (title: string, status: number) => ({ data: undefined, error: { title, status }, response: new Response(null, { status }) });
  const POST = vi.fn(async (path: string, init?: { body?: { email?: string; password?: string; totpCode?: string; code?: string } }) => {
    const body = init?.body ?? {};
    if (path === "/customers") {
      if ((body.password ?? "").length < 12) return failure("identity.weak_password", 400);
      if (users.has(body.email ?? "")) return failure("identity.email_taken", 409);
      users.set(body.email ?? "", body.password ?? "");
      return found({ customerId: "c-1" });
    }
    if (path === "/sessions") {
      if (users.get(body.email ?? "") !== body.password) return failure("identity.invalid_credentials", 401);
      if (enabled && !body.totpCode) return failure("identity.totp_required", 401);
      if (enabled && body.totpCode !== validCode) return failure("identity.invalid_credentials", 401);
      return found({ accessToken: "token-1", tokenType: "Bearer", expiresInSeconds: 1800, customerId: "c-1" });
    }
    if (path === "/me/totp") return found({ secret: "JBSWY3DPEHPK3PXP", otpauthUri: "otpauth://totp/Lab:ana?secret=JBSWY3DPEHPK3PXP" });
    if (body.code === validCode) {
      enabled = true;
      return { data: undefined, error: undefined, response: new Response(null, { status: 204 }) };
    }
    return failure("identity.totp_invalid", 400);
  });
  const GET = vi.fn(async () => found({ customerId: "c-1", email: "ana@example.com", totpEnabled: enabled }));
  return { api: { identity: { GET, POST } } as unknown as AuthApi, GET, POST };
}
