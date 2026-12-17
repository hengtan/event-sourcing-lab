import type { Page, Route } from "@playwright/test";

export const CURRENT = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
export const SAVINGS = "7d1e5a90-3c2b-4f6a-8e1d-2a9b4c6d9911";
export const STRANGER = "99999999-8888-4777-8666-555555555555";
export const TRANSFER = "5f0c2d7e-9a41-4b7c-8f15-3e6d2c1b7a90";
export const CORRELATION = "c0ffee00-1111-4222-8333-444455556666";

const day = 86_400_000;
const NOW = Date.parse("2026-12-09T12:00:00Z");

export interface StubPosting {
  ledger: string;
  ledgerName: string;
  accountId: string | null;
  debit: number;
  credit: number;
}

export interface StubLine {
  id: string;
  kind: string;
  eventType: string;
  amount: number;
  at: string;
  reference: string | null;
  merchant: string | null;
  counterpartyAccountId: string | null;
  correlationId: string | null;
  revision: number | null;
}

export interface StubEntry {
  id: string;
  revision: number;
  kind: string;
  eventType: string;
  at: string;
  reference: string | null;
  counterpartyAccountId: string | null;
  correlationId: string | null;
  postings: StubPosting[];
}

export interface StubAccount {
  id: string;
  currency: string;
  lines: StubLine[];
  entries: StubEntry[];
}

export interface StubTransfer {
  transferId: string;
  status: string;
  failureReason: string | null;
  history: string[];
  fromAccountId: string;
  toAccountId: string;
  amount: number;
  startedAt: string;
  updatedAt: string;
  steps: { entry: string; at: string | null }[];
  correlationId: string | null;
  receiptCode: string | null;
}

export interface StubBank {
  id: string;
  name: string;
  currency: string;
  timeZone: string;
  locale: string;
}

interface Movement {
  ago: number;
  amount: number;
  kind: "deposit" | "withdrawal" | "card-purchase" | "transfer-out";
  reference?: string;
  merchant?: string;
  counterparty?: string;
}

const events: Record<Movement["kind"], string> = {
  deposit: "MoneyDeposited",
  withdrawal: "MoneyWithdrawn",
  "card-purchase": "CardPurchaseAuthorized",
  "transfer-out": "MoneyTransferred",
};

const other: Record<Movement["kind"], [string, string]> = {
  deposit: ["1010", "Caixa e liquidação"],
  withdrawal: ["1010", "Caixa e liquidação"],
  "card-purchase": ["2020", "Rede do cartão a pagar"],
  "transfer-out": ["2040", "Compensação de transferências"],
};

const lineId = (account: string, revision: number): string => `${account}:${String(revision).padStart(10, "0")}`;

function postingsOf(account: string, movement: Movement): StubPosting[] {
  const value = Math.abs(movement.amount);
  const customer = { ledger: "2010", ledgerName: "Depósitos de clientes", accountId: account };
  const [ledger, ledgerName] = other[movement.kind];
  const counter = { ledger, ledgerName, accountId: null };
  return movement.amount > 0
    ? [{ ...counter, debit: value, credit: 0 }, { ...customer, debit: 0, credit: value }]
    : [{ ...customer, debit: value, credit: 0 }, { ...counter, debit: 0, credit: value }];
}

export function account(id: string, movements: readonly Movement[], currency = "BRL"): StubAccount {
  const first = movements.length ? Math.max(...movements.map((m) => m.ago)) : 0;
  const lines: StubLine[] = [{ id: lineId(id, 0), kind: "account-opened", eventType: "AccountOpened", amount: 0, at: new Date(NOW - (first + 0.2) * day).toISOString(), reference: null, merchant: null, counterpartyAccountId: null, correlationId: null, revision: 0 }];
  const entries: StubEntry[] = [];
  movements.forEach((m, i) => {
    const revision = i + 1;
    const at = new Date(NOW - m.ago * day).toISOString();
    const correlationId = `${CORRELATION.slice(0, -4)}${String(revision).padStart(4, "0")}`;
    lines.push({ id: lineId(id, revision), kind: m.kind, eventType: events[m.kind], amount: m.amount, at, reference: m.reference ?? null, merchant: m.merchant ?? null, counterpartyAccountId: m.counterparty ?? null, correlationId, revision });
    entries.push({ id: lineId(id, revision), revision, kind: m.kind, eventType: events[m.kind], at, reference: m.reference ?? null, counterpartyAccountId: m.counterparty ?? null, correlationId, postings: postingsOf(id, m) });
  });
  return { id, currency, lines, entries };
}

export const currentMovements: readonly Movement[] = [
  { ago: 40, amount: 2500, kind: "deposit", reference: "Salary" },
  { ago: 35, amount: -820, kind: "withdrawal" },
  { ago: 27, amount: -45, kind: "transfer-out", reference: "seed:b:debit", counterparty: STRANGER },
  { ago: 12, amount: -300, kind: "transfer-out", reference: "seed:a:debit", counterparty: SAVINGS },
  { ago: 6, amount: 1800, kind: "deposit", reference: "Salary" },
  { ago: 2, amount: -212.4, kind: "card-purchase", merchant: "Market Hall" },
  { ago: 0.5, amount: -64.9, kind: "card-purchase", merchant: "Corner Coffee" },
];

export const savingsMovements: readonly Movement[] = [
  { ago: 30, amount: 1200, kind: "deposit", reference: "Transfer from Bank" },
  { ago: 12, amount: 300, kind: "deposit", reference: "seed:a:credit", counterparty: CURRENT },
];

export const balanceOf = (a: StubAccount): number => Math.round(a.lines.reduce((sum, l) => sum + l.amount, 0) * 100) / 100;

const stamp = (seconds: number): string => new Date(NOW - 3_600_000 + seconds * 1000).toISOString();

export function transfer(status: "Completed" | "Compensated", over: Partial<StubTransfer> = {}): StubTransfer {
  const history = status === "Completed"
    ? ["debit-source:done", "credit-destination:done", "notify-participants:done", "completed"]
    : ["debit-source:done", "credit-destination:failed", "debit-source:compensated", "compensated"];
  return {
    transferId: TRANSFER,
    status,
    failureReason: status === "Completed" ? null : "Destination account was not found.",
    history,
    fromAccountId: CURRENT,
    toAccountId: status === "Completed" ? SAVINGS : STRANGER,
    amount: 150,
    startedAt: stamp(0),
    updatedAt: stamp(history.length),
    steps: history.map((entry, i) => ({ entry, at: stamp(i + 1) })),
    correlationId: CORRELATION,
    receiptCode: status === "Completed" ? "TRF-8kQ2xzAb" : null,
    ...over,
  };
}

export const banks: readonly StubBank[] = [
  { id: "br", name: "Meridian Brasil", currency: "BRL", timeZone: "America/Sao_Paulo", locale: "pt-BR" },
  { id: "uk", name: "Meridian UK", currency: "GBP", timeZone: "Europe/London", locale: "en-GB" },
  { id: "us", name: "Meridian US", currency: "USD", timeZone: "America/New_York", locale: "en-US" },
];

export interface StubOptions {
  signedIn?: boolean;
  email?: string;
  tenant?: string;
  roles?: string[];
  locale?: "pt-BR" | "en";
  engineering?: boolean;
  accounts?: readonly StubAccount[];
  transfers?: readonly StubTransfer[];
  banks?: readonly StubBank[];
}

export interface Stubbed {
  unexpected: string[];
}

const problem = (route: Route, status: number, title: string) =>
  route.fulfill({ status, contentType: "application/problem+json", body: JSON.stringify({ title, status }) });

/**
 * Answers every call the console makes with fixed data, so a screen can be checked in a browser with no service behind it.
 * A call that has no answer here is recorded in `unexpected` and refused, never passed on to a real backend.
 */
export async function stubConsole(page: Page, options: StubOptions = {}): Promise<Stubbed> {
  const signedIn = options.signedIn ?? true;
  const accounts = options.accounts ?? [];
  const transfers = options.transfers ?? [];
  const unexpected: string[] = [];
  const profile = {
    customerId: "3f6a1c2e-5b7d-4e8f-9a0b-1c2d3e4f5a6b",
    tenantId: options.tenant ?? "br",
    email: options.email ?? "carla@example.com",
    roles: options.roles ?? ["customer"],
    expiresAt: new Date(Date.now() + 8 * 3_600_000).toISOString(),
  };

  await page.addInitScript(
    ({ locale, engineering }) => {
      localStorage.setItem("lab.locale", locale);
      localStorage.setItem("lab.engineering", engineering ? "1" : "0");
    },
    { locale: options.locale ?? "pt-BR", engineering: options.engineering ?? false },
  );

  await page.route(/\/(bff|api)\//, (route) => {
    unexpected.push(`${route.request().method()} ${new URL(route.request().url()).pathname}`);
    return problem(route, 501, "stub.missing");
  });

  await page.route(/\/bff\/session$/, (route) => {
    const method = route.request().method();
    if (method === "DELETE") return route.fulfill({ status: 204 });
    if (method === "GET" && signedIn) return route.fulfill({ json: profile });
    return problem(route, 401, method === "GET" ? "session.missing" : "identity.invalid_credentials");
  });

  await page.route(/\/api\/identity\/banks$/, (route) => route.fulfill({ json: options.banks ?? banks }));

  await page.route(/\/api\/accounts\/accounts$/, (route) =>
    route.fulfill({ json: { accounts: accounts.map((a) => ({ accountId: a.id, currency: a.currency, tenantId: profile.tenantId })) } }),
  );

  await page.route(/\/api\/accounts\/accounts\/[0-9a-f-]{36}\/(ledger|statement|journal|stream)$/, (route) => {
    const [, id, resource] = /accounts\/([0-9a-f-]{36})\/(\w+)$/.exec(new URL(route.request().url()).pathname)!;
    const found = accounts.find((a) => a.id === id);
    if (resource === "stream") return problem(route, 429, "stream.too_many");
    if (!found) return problem(route, 404, "aggregate.not_found");
    if (resource === "ledger") return route.fulfill({ json: { accountId: found.id, balance: balanceOf(found), version: found.lines.length - 1, currency: found.currency, holderId: profile.customerId } });
    if (resource === "statement") return route.fulfill({ json: { accountId: found.id, balance: balanceOf(found), lines: found.lines } });
    return route.fulfill({ json: { accountId: found.id, entries: found.entries } });
  });

  await page.route(/\/api\/transfers\/transfers\/[0-9a-f-]{36}(\/stream)?$/, (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/stream")) return problem(route, 429, "stream.too_many");
    const found = transfers.find((t) => path.endsWith(t.transferId));
    return found ? route.fulfill({ json: found }) : problem(route, 404, "aggregate.not_found");
  });

  return { unexpected };
}
