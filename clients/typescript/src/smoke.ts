import { createHmac } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { createLabClient, errorCode, newIdempotencyKey } from "./index.js";

const session: { token?: string; customerId?: string } = {};
const lab = createLabClient({}, { token: () => session.token });
const ORIGIN = { Origin: "http://localhost:5173" };
const adminKey = process.env.ADMIN_API_KEY ?? "dev-admin-key";
const covered = new Map<string, number>();

async function call<T extends { response: Response }>(operationId: string, run: () => Promise<T>): Promise<T> {
  const result = await run();
  covered.set(operationId, result.response.status);
  return result;
}

async function eventually<T>(what: string, read: () => Promise<T | undefined>, seconds = 30): Promise<T> {
  const until = Date.now() + seconds * 1000;
  for (;;) {
    const value = await read();
    if (value !== undefined) return value;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise((r) => setTimeout(r, 400));
  }
}

function expect(condition: boolean, message: string): asserts condition {
  if (!condition) throw new Error(`smoke failed: ${message}`);
}

function totp(secret: string, at = Date.now()): string {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = 0;
  let value = 0;
  const key: number[] = [];
  for (const c of secret) {
    value = (value << 5) | alphabet.indexOf(c);
    bits += 5;
    if (bits >= 8) {
      key.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 30000)));
  const hash = createHmac("sha1", Buffer.from(key)).update(counter).digest();
  const offset = hash[hash.length - 1]! & 0x0f;
  const binary = ((hash[offset]! & 0x7f) << 24) | (hash[offset + 1]! << 16) | (hash[offset + 2]! << 8) | hash[offset + 3]!;
  return String(binary % 1_000_000).padStart(6, "0");
}

async function identity() {
  const email = `smoke-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `smoke ${crypto.randomUUID()}`;
  const registered = await call("register", () => lab.identity.POST("/customers", { body: { email, password } }));
  expect(registered.response.status === 201 && !!registered.data?.customerId, "register");
  const taken = await lab.identity.POST("/customers", { body: { email, password } });
  expect(taken.response.status === 409 && errorCode(taken.error) === "identity.email_taken", "a second registration is refused");
  const wrong = await lab.identity.POST("/sessions", { body: { email, password: `${password}x` } });
  expect(wrong.response.status === 401, "a wrong password is a 401");
  const login = await call("login", () => lab.identity.POST("/sessions", { body: { email, password } }));
  expect(login.response.status === 200 && !!login.data?.accessToken, "login");
  session.token = login.data!.accessToken;
  session.customerId = registered.data!.customerId;
  const profile = await call("getProfile", () => lab.identity.GET("/me", { params: { header: {} } }));
  expect(profile.data?.email === email && profile.data.totpEnabled === false, "getProfile");
  const enrollment = await call("enrollTotp", () => lab.identity.POST("/me/totp", { params: { header: {} } }));
  expect(enrollment.response.status === 200 && !!enrollment.data?.secret, "enrollTotp");
  const confirmed = await call("confirmTotp", () => lab.identity.POST("/me/totp/confirm", { body: { code: totp(enrollment.data!.secret) } }));
  expect(confirmed.response.status === 204, "confirmTotp");
  const banks = await call("listBanks", () => lab.identity.GET("/banks"));
  expect(banks.response.status === 200 && (banks.data?.length ?? 0) >= 3 && banks.data!.some((b) => b.currency === "GBP"), "listBanks");
  const settings = await call("getTenantSettings", () => lab.identity.GET("/tenants/{id}/settings", { params: { path: { id: "uk" }, header: {} } }));
  expect(settings.response.status === 403, "a customer cannot read tenant settings");
  const anonymous = await createLabClient().identity.GET("/tenants/{id}/settings", { params: { path: { id: "uk" }, header: {} } });
  expect(anonymous.response.status === 401, "tenant settings without a token is a 401");
}

async function withoutATokenEveryProtectedRouteIs401() {
  const bare = createLabClient();
  const id = crypto.randomUUID();
  const refused = [
    await bare.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } }),
    await bare.orders.GET("/orders/{id}", { params: { path: { id }, header: {} } }),
    await bare.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } }),
    await bare.identity.GET("/me", { params: { header: {} } }),
  ];
  expect(refused.every((r) => r.response.status === 401), "no token, no access");
}

const header = (extra: Record<string, string> = {}) => ({ ...ORIGIN, ...extra });
const month = new Date().toISOString().slice(0, 7);

async function accounts() {
  const holderId = session.customerId!;
  const opened = await call("openAccount", () =>
    lab.accounts.POST("/accounts", { params: { header: { "Idempotency-Key": newIdempotencyKey() } }, body: { holderId, currency: "BRL" } }));
  const id = opened.data?.accountId;
  expect(opened.response.status === 201 && !!id, "openAccount");
  const path = { id };

  const deposit = await call("deposit", () =>
    lab.accounts.POST("/accounts/{id}/deposits", { params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 1000 } }));
  expect(deposit.data?.balance === 1000, "deposit balance");
  const withdraw = await call("withdraw", () =>
    lab.accounts.POST("/accounts/{id}/withdrawals", { params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 100 } }));
  expect(withdraw.data?.balance === 900, "withdraw balance");
  const card = await call("authorizeCardPurchase", () =>
    lab.accounts.POST("/accounts/{id}/card-purchases", { params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 50, merchant: "Smoke Store" } }));
  expect(card.data?.balance === 850, "card purchase balance");

  const overdraw = await lab.accounts.POST("/accounts/{id}/withdrawals", {
    params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 999_999 } });
  expect(overdraw.response.status === 422 && errorCode(overdraw.error) === "account.insufficient_funds", "a refused write exposes its stable error code");

  const other = await lab.accounts.POST("/accounts", { params: { header: { "Idempotency-Key": newIdempotencyKey() } }, body: { holderId, currency: "BRL" } });
  const transferOut = await call("transferOut", () =>
    lab.accounts.POST("/accounts/{id}/transfers-out", { params: { path, header: {} }, body: { destinationAccountId: other.data!.accountId, amount: 10, reference: `smoke:${crypto.randomUUID()}` } }));
  expect(transferOut.response.status === 200, "transferOut");

  const ledger = await call("getLedger", () => lab.accounts.GET("/accounts/{id}/ledger", { params: { path, header: {} } }));
  expect(ledger.data?.balance === 840, "ledger balance");
  await eventually("account read model", async () => {
    const r = await call("getAccount", () => lab.accounts.GET("/accounts/{id}", { params: { path, header: {} } }));
    return r.data?.balance === 840 ? r : undefined;
  });
  const statement = await eventually("statement", async () => {
    const r = await call("getStatement", () => lab.accounts.GET("/accounts/{id}/statement", { params: { path, header: {} } }));
    return (r.data?.lines.length ?? 0) >= 5 ? r : undefined;
  });
  expect(statement.data!.lines.some((l) => l.kind === "card-purchase"), "statement shows the card purchase");
  await eventually("monthly spending", async () => {
    const r = await call("getSpending", () => lab.accounts.GET("/accounts/{id}/spending/{month}", { params: { path: { id, month }, header: {} } }));
    return r.data?.spent === 160 ? r : undefined;
  });
  const journal = await eventually("journal", async () => {
    const r = await call("getJournal", () => lab.accounts.GET("/accounts/{id}/journal", { params: { path, header: {} } }));
    return (r.data?.entries.length ?? 0) >= 4 ? r : undefined;
  });
  expect(journal.data!.entries.every((e) => e.postings.reduce((sum, p) => sum + p.debit - p.credit, 0) === 0), "every journal entry balances");
  const reconciliation = await call("reconcile", () => lab.accounts.GET("/admin/reconciliation", { params: { header: { "X-Admin-Key": adminKey } } }));
  expect(reconciliation.data?.healthy === true && reconciliation.data.balanced, "the reconciliation is healthy");
  const balanceAt = await call("getBalanceAt", () =>
    lab.accounts.GET("/accounts/{id}/balance-at", { params: { path, query: { at: new Date().toISOString() }, header: {} } }));
  expect(balanceAt.data?.balance === 840, "time travel balance");
  const refused = await lab.accounts.POST("/admin/projections/{name}/rebuild", {
    params: { path: { name: "accounts-monthly-spending" }, header: { "X-Admin-Key": "wrong-key" } } });
  expect(refused.response.status === 401, "a wrong admin key is a 401");
  const rebuild = await call("rebuildProjection", () =>
    lab.accounts.POST("/admin/projections/{name}/rebuild", { params: { path: { name: "accounts-monthly-spending" }, header: { "X-Admin-Key": adminKey } } }));
  expect(rebuild.response.status === 202, "rebuildProjection");
  return { from: id, to: other.data!.accountId };
}

async function checkout() {
  const sku = `smoke-${crypto.randomUUID().slice(0, 8)}`;
  const stock = await call("setStock", () => lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 5 } }));
  expect(stock.data?.available === 5, "setStock");
  const customerId = session.customerId!;
  const orderId = newIdempotencyKey();
  const placed = await call("placeOrder", () =>
    lab.orders.POST("/orders", { params: { header: { "Idempotency-Key": orderId } }, body: { customerId, customerEmail: "smoke@example.com", lines: [{ sku, quantity: 1, unitPrice: 25 }] } }));
  expect(placed.response.status === 202, "placeOrder");
  const id = placed.data!.orderId;

  await eventually("order completed", async () => {
    const r = await call("getOrder", () => lab.orders.GET("/orders/{id}", { params: { path: { id }, header: {} } }));
    return r.data?.status === "Completed" ? r : undefined;
  });
  const orderPath = { orderId: id };
  await eventually("payment", async () => {
    const r = await call("getPayment", () => lab.payments.GET("/payments/{orderId}", { params: { path: orderPath, header: {} } }));
    return r.data ? r : undefined;
  });
  await eventually("invoice", async () => {
    const r = await call("getInvoice", () => lab.invoices.GET("/invoices/{orderId}", { params: { path: orderPath, header: {} } }));
    return r.data ? r : undefined;
  });
  const notified = await eventually("notification", async () => {
    const r = await call("getNotifications", () => lab.notifications.GET("/notifications/{orderId}", { params: { path: orderPath, header: {} } }));
    return r.data && r.data.length > 0 ? r : undefined;
  });
  expect(notified.data!.some((n) => n.recipient === "smoke@example.com"), "notification reveals the e-mail before erasure");
  const flag = await call("getFraudFlag", () => lab.antifraud.GET("/flags/{orderId}", { params: { path: orderPath, header: {} } }));
  expect([200, 404].includes(flag.response.status), "getFraudFlag answers with a declared status");
  const left = await call("getStock", () => lab.inventory.GET("/stock/{sku}", { params: { path: { sku }, header: {} } }));
  expect(left.data?.available === 4, "stock was reserved");

  const erased = await call("erasePersonalData", () =>
    lab.orders.DELETE("/customers/{customerId}/personal-data", { params: { path: { customerId }, header: {} } }));
  expect(erased.response.status === 204, "erasePersonalData");
  const after = await lab.notifications.GET("/notifications/{orderId}", { params: { path: orderPath, header: {} } });
  expect(after.data!.every((n) => n.recipient === "[erased]"), "the e-mail is gone after erasure");
}

async function transfers(from: string, to: string) {
  const id = newIdempotencyKey();
  const started = await call("startTransfer", () =>
    lab.transfers.POST("/transfers", { params: { header: { "Idempotency-Key": id } }, body: { fromAccountId: from, toAccountId: to, amount: 20 } }));
  expect(started.response.status === 202, "startTransfer");
  const done = await eventually("transfer completed", async () => {
    const r = await call("getTransfer", () => lab.transfers.GET("/transfers/{id}", { params: { path: { id: started.data!.transferId }, header: {} } }));
    return r.data?.status === "Completed" ? r : undefined;
  });
  expect(done.data!.history.includes("debit-source:done"), "the saga history is readable");
}

async function unknownIdsAnswerWithAProblem() {
  const id = crypto.randomUUID();
  const path = { orderId: id };
  const found = [
    ["order.not_found", await lab.orders.GET("/orders/{id}", { params: { path: { id }, header: {} } })],
    ["payment.not_found", await lab.payments.GET("/payments/{orderId}", { params: { path, header: {} } })],
    ["invoice.not_found", await lab.invoices.GET("/invoices/{orderId}", { params: { path, header: {} } })],
    ["fraud_flag.not_found", await lab.antifraud.GET("/flags/{orderId}", { params: { path, header: {} } })],
    ["stock.not_found", await lab.inventory.GET("/stock/{sku}", { params: { path: { sku: `unknown-${id}` }, header: {} } })],
    ["transfer.not_found", await lab.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } })],
  ] as const;
  for (const [code, result] of found) {
    expect(result.response.status === 404 && errorCode(result.error) === code, `${code} arrives as a problem document with a stable code`);
  }
}

async function corsFromTheFrontOrigin() {
  for (const [name, port] of Object.entries({ accounts: 5080, orders: 5081, inventory: 5082, payments: 5083, invoices: 5084, notifications: 5085, antifraud: 5086, transfers: 5087, identity: 5088 })) {
    const r = await fetch(`http://localhost:${port}/health`, {
      method: "OPTIONS",
      headers: { ...header(), "Access-Control-Request-Method": "POST", "Access-Control-Request-Headers": "content-type,idempotency-key" },
    });
    expect(r.headers.get("access-control-allow-origin") === "http://localhost:5173", `${name} allows the front origin`);
  }
}

function contractOperations(): string[] {
  const dir = new URL("../../../contracts/openapi/", import.meta.url).pathname;
  const ids: string[] = [];
  for (const file of readdirSync(dir).filter((f) => f.endsWith(".json"))) {
    const doc = JSON.parse(readFileSync(join(dir, file), "utf8"));
    for (const item of Object.values<Record<string, { operationId?: string }>>(doc.paths))
      for (const op of Object.values(item)) if (op.operationId) ids.push(op.operationId);
  }
  return ids.sort();
}

await identity();
await withoutATokenEveryProtectedRouteIs401();
const { from, to } = await accounts();
await checkout();
await transfers(from, to);
await unknownIdsAnswerWithAProblem();
await corsFromTheFrontOrigin();

const all = contractOperations();
const missing = all.filter((id) => !covered.has(id));
for (const id of all) console.log(`  ${covered.has(id) ? "ok  " : "MISS"} ${id.padEnd(24)} ${covered.get(id) ?? ""}`);
console.log(`\n${all.length - missing.length}/${all.length} operations exercised through the typed client`);
if (missing.length > 0) {
  console.error(`not exercised: ${missing.join(", ")}`);
  process.exit(1);
}
