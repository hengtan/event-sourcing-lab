import { vi } from "vitest";
import type { AccountsApi } from "../lib/lab";

export interface FakeLine {
  id: string;
  kind: string;
  eventType: string;
  amount: number;
  at: string;
  reference: string | null;
}

export interface FakeOptions {
  lag?: number;
  failNextWriteWith?: { status: number; title: string };
  loseNextResponse?: boolean;
}

const response = (status: number, headers: Record<string, string> = {}) => ({ status, ok: status < 300, headers: new Headers(headers) });

export function fakeAccounts(id: string, options: FakeOptions = {}) {
  const lines: FakeLine[] = [{ id: `${id}:0`, kind: "account-opened", eventType: "AccountOpened", amount: 0, at: "2026-12-01T10:00:00Z", reference: null }];
  let balance = 0;
  let lag = options.lag ?? 0;
  let failure = options.failNextWriteWith;
  let lose = options.loseNextResponse ?? false;
  const keys: string[] = [];
  const stored = new Map<string, unknown>();
  const stamp = () => new Date(Date.parse("2026-12-01T10:00:00Z") + lines.length * 60_000).toISOString();
  const kinds: Record<string, string> = { deposits: "deposit", withdrawals: "withdrawal", "card-purchases": "card-purchase" };

  const GET = vi.fn(async (path: string, init: { params: { query?: { at: string } } }) => {
    if (path === "/accounts") return { data: { accounts: [{ accountId: id, currency: "BRL", tenantId: "br" }] }, response: response(200) };
    if (path.endsWith("/ledger")) return { data: { accountId: id, balance, version: lines.length - 1, currency: "BRL", holderId: id }, response: response(200) };
    if (path.endsWith("/statement")) {
      const visible = lag > 0 ? lines.slice(0, lines.length - 1) : [...lines];
      if (lag > 0) lag -= 1;
      return { data: { accountId: id, balance, lines: visible }, response: response(200) };
    }
    if (path.endsWith("/balance-at")) {
      const at = init.params.query!.at;
      const applied = lines.filter((l) => l.at <= at);
      let b = 0;
      for (const l of applied) b += l.amount;
      return { data: { accountId: id, at, balance: b, eventsApplied: applied.length }, response: response(200) };
    }
    return { error: { title: "aggregate.not_found" }, response: response(404) };
  });

  const POST = vi.fn(async (path: string, init: { params: { header: { "Idempotency-Key": string } }; body: { amount: number } }) => {
    const key = init.params.header["Idempotency-Key"];
    keys.push(key);
    if (stored.has(key)) return { data: stored.get(key), response: response(200, { "X-Correlation-Id": "corr-1", "Idempotency-Replayed": "true" }) };
    if (failure) {
      const f = failure;
      failure = undefined;
      return { error: { title: f.title, status: f.status }, response: response(f.status) };
    }
    const kind = kinds[path.split("/").pop()!]!;
    const amount = init.body.amount;
    if (kind !== "deposit" && amount > balance) return { error: { title: "account.insufficient_funds" }, response: response(422) };
    const signed = kind === "deposit" ? amount : -amount;
    balance += signed;
    lines.push({ id: `${id}:${lines.length}`, kind, eventType: { deposit: "MoneyDeposited", withdrawal: "MoneyWithdrawn", "card-purchase": "CardPurchaseAuthorized" }[kind]!, amount: signed, at: stamp(), reference: null });
    lag = options.lag ?? 0;
    const data = { accountId: id, balance, version: lines.length - 1, currency: "BRL", holderId: id };
    stored.set(key, data);
    if (lose) {
      lose = false;
      throw new TypeError("Failed to fetch");
    }
    return { data, response: response(200, { "X-Correlation-Id": "corr-1" }) };
  });

  return { api: { accounts: { GET, POST } } as unknown as AccountsApi, GET, POST, keys };
}
