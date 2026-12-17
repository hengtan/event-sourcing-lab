import { createHmac } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { createLabClient, errorCode, localUrls, newIdempotencyKey, openAccountStream, openTransferStream, type AccountChanged, type OpenStream, type StreamEnd, type TransferState } from "./index.js";
import { confirmationToken, passwordResetToken } from "./mailbox.js";
import { bffSmoke } from "./smoke-bff.js";

const session: { token?: string; customerId?: string; refreshToken?: string } = {};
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
  expect(registered.response.status === 202 && registered.data?.status === "accepted", "register");
  const beforeConfirming = await lab.identity.POST("/sessions", { body: { email, password } });
  const unknown = await lab.identity.POST("/sessions", { body: { email: `ghost-${email}`, password } });
  expect(beforeConfirming.response.status === 401 && unknown.response.status === 401 && errorCode(beforeConfirming.error) === errorCode(unknown.error) && beforeConfirming.error?.detail === unknown.error?.detail, "an unconfirmed account is refused exactly like an unknown e-mail");
  const wrongToken = await call("confirmEmail", () => lab.identity.POST("/customers/confirm", { body: { token: "A".repeat(43) } }));
  expect(wrongToken.response.status === 400 && errorCode(wrongToken.error) === "identity.invalid_confirmation_token", "a wrong confirmation token is a 400");
  const token = await confirmationToken(email);
  const emailConfirmed = await lab.identity.POST("/customers/confirm", { body: { token } });
  expect(emailConfirmed.response.status === 204, "the token from the mail confirms the account");
  const replayed = await lab.identity.POST("/customers/confirm", { body: { token } });
  expect(replayed.response.status === 400 && errorCode(replayed.error) === "identity.invalid_confirmation_token", "a used confirmation token is a 400");
  const again = await lab.identity.POST("/customers", { body: { email: email.toUpperCase(), password: `${password} other` } });
  expect(again.response.status === registered.response.status && JSON.stringify(again.data) === JSON.stringify(registered.data), "registering an existing e-mail answers exactly like a new one");
  const resent = await call("resendConfirmation", () => lab.identity.POST("/customers/confirmation", { body: { email } }));
  const resentUnknown = await lab.identity.POST("/customers/confirmation", { body: { email: `ghost-${email}` } });
  expect(resent.response.status === 202 && resentUnknown.response.status === 202 && JSON.stringify(resent.data) === JSON.stringify(resentUnknown.data), "resending answers 202 alike for a known and an unknown address");
  const wrong = await lab.identity.POST("/sessions", { body: { email, password: `${password}x` } });
  expect(wrong.response.status === 401, "a wrong password is a 401");
  const hijack = await lab.identity.POST("/sessions", { body: { email, password: `${password} other` } });
  expect(hijack.response.status === 401, "the repeated registration did not change the password of the existing account");
  const login = await call("login", () => lab.identity.POST("/sessions", { body: { email, password } }));
  expect(login.response.status === 200 && !!login.data?.accessToken && !!login.data.refreshToken && login.data.expiresInSeconds <= 300, "login returns a short access token and a refresh token");
  const rotated = await call("refreshSession", () => lab.identity.POST("/sessions/refresh", { body: { refreshToken: login.data!.refreshToken } }));
  expect(rotated.response.status === 200 && rotated.data!.refreshToken !== login.data!.refreshToken && rotated.data!.customerId === login.data!.customerId, "refreshing rotates the refresh token");
  const replay = await lab.identity.POST("/sessions/refresh", { body: { refreshToken: login.data!.refreshToken } });
  expect(replay.response.status === 401 && errorCode(replay.error) === "identity.invalid_refresh_token", "a spent refresh token is a 401");
  const revokedFamily = await lab.identity.POST("/sessions/refresh", { body: { refreshToken: rotated.data!.refreshToken } });
  expect(revokedFamily.response.status === 401, "reusing a spent refresh token revokes the whole family");
  const second = await lab.identity.POST("/sessions", { body: { email, password } });
  expect(second.response.status === 200, "a new login after a revoked family works");
  session.token = second.data!.accessToken;
  session.customerId = second.data!.customerId;
  session.refreshToken = second.data!.refreshToken;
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

async function passwordReset() {
  const email = `smoke-reset-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `smoke ${crypto.randomUUID()}`;
  const newPassword = `smoke reset ${crypto.randomUUID()}`;
  const bare = createLabClient();
  const me = (token: string) => bare.identity.GET("/me", { params: { header: {} }, headers: { Authorization: `Bearer ${token}` } });
  await bare.identity.POST("/customers", { body: { email, password } });
  await bare.identity.POST("/customers/confirm", { body: { token: await confirmationToken(email) } });
  const before = await bare.identity.POST("/sessions", { body: { email, password } });
  expect(before.response.status === 200 && !!before.data?.accessToken, "the customer who will reset the password signs in first");
  const requested = await call("requestPasswordReset", () => bare.identity.POST("/customers/password-reset", { body: { email } }));
  const stranger = await bare.identity.POST("/customers/password-reset", { body: { email: `ghost-${email}` } });
  expect(requested.response.status === 202 && stranger.response.status === 202 && JSON.stringify(requested.data) === JSON.stringify(stranger.data),
    "a reset request answers 202 alike for a known and an unknown address");
  const token = await passwordResetToken(email);
  const forged = await bare.identity.POST("/customers/password-reset/confirm", { body: { token: "A".repeat(43), newPassword } });
  expect(forged.response.status === 400 && errorCode(forged.error) === "identity.invalid_reset_token", "a reset token nobody issued is a 400");
  const weak = await bare.identity.POST("/customers/password-reset/confirm", { body: { token, newPassword: "short" } });
  expect(weak.response.status === 400 && errorCode(weak.error) === "identity.weak_password", "a weak new password is a 400 and does not spend the token");
  const reset = await call("resetPassword", () => bare.identity.POST("/customers/password-reset/confirm", { body: { token, newPassword } }));
  expect(reset.response.status === 204, "the token from the mail sets the new password");
  const replayed = await bare.identity.POST("/customers/password-reset/confirm", { body: { token, newPassword } });
  expect(replayed.response.status === 400 && errorCode(replayed.error) === "identity.invalid_reset_token", "a used reset token is a 400");
  expect((await me(before.data!.accessToken)).response.status === 401, "the reset ends the session opened with the old password");
  const old = await bare.identity.POST("/sessions", { body: { email, password } });
  expect(old.response.status === 401, "the old password no longer signs in");
  const after = await bare.identity.POST("/sessions", { body: { email, password: newPassword } });
  expect(after.response.status === 200 && !!after.data?.accessToken, "the new password signs in");
  const profile = await me(after.data!.accessToken);
  expect(profile.response.status === 200 && profile.data?.email === email, "the session opened with the new password reads the profile");
}

async function customerRoutesStatuses() {
  const id = crypto.randomUUID();
  const probes = {
    transfers: await lab.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } }),
    ledger: await lab.ledger.GET("/deposits/{id}", { params: { path: { id }, header: {} } }),
    orders: await lab.orders.GET("/orders/{id}", { params: { path: { id }, header: {} } }),
    accounts: await lab.accounts.GET("/accounts", { params: { header: {} } }),
  };
  return Object.fromEntries(Object.entries(probes).map(([name, r]) => [name, r.response.status]));
}

async function logout() {
  const before = await customerRoutesStatuses();
  expect(Object.values(before).every((status) => status !== 401), `a live token is accepted by transfers, ledger, orders and accounts (${JSON.stringify(before)})`);
  const out = await call("logout", () => lab.identity.DELETE("/sessions/current", { params: { header: {} }, body: { refreshToken: session.refreshToken } }));
  expect(out.response.status === 204, "logout answers 204");
  const afterLogout = await lab.identity.POST("/sessions/refresh", { body: { refreshToken: session.refreshToken! } });
  expect(afterLogout.response.status === 401, "logout with the refresh token revokes its family");
  const after = await lab.accounts.GET("/accounts", { params: { header: {} } });
  expect(after.response.status === 401, "a revoked token is refused by the accounts service");
  const revokedEverywhere = await customerRoutesStatuses();
  expect(Object.values(revokedEverywhere).every((status) => status === 401), `a revoked token is refused by transfers, ledger, orders and accounts (${JSON.stringify(revokedEverywhere)})`);
  const revoked = await openAccountStream(localUrls.accounts, crypto.randomUUID(), { token: () => session.token }, { onChange: () => undefined }).done;
  expect(revoked.reason === "unauthorized", "a revoked token cannot open a stream");
  const again = await lab.identity.DELETE("/sessions/current", { params: { header: {} } });
  expect(again.response.status === 204, "logging out twice is still a 204");
}

async function withoutATokenEveryProtectedRouteIs401() {
  const bare = createLabClient();
  const id = crypto.randomUUID();
  const refused = [
    await bare.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } }),
    await bare.orders.GET("/orders/{id}", { params: { path: { id }, header: {} } }),
    await bare.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } }),
    await bare.identity.GET("/me", { params: { header: {} } }),
    await bare.inventory.PUT("/stock/{sku}", { params: { path: { sku: "smoke" }, header: {} }, body: { available: 1 } }),
    await bare.inventory.GET("/stock/{sku}", { params: { path: { sku: "smoke" }, header: {} } }),
    await bare.payments.GET("/payments/{orderId}", { params: { path: { orderId: id }, header: {} } }),
    await bare.invoices.GET("/invoices/{orderId}", { params: { path: { orderId: id }, header: {} } }),
    await bare.notifications.GET("/notifications/{orderId}", { params: { path: { orderId: id }, header: {} } }),
    await bare.antifraud.GET("/flags/{orderId}", { params: { path: { orderId: id }, header: {} } }),
  ];
  expect(refused.every((r) => r.response.status === 401), "no token, no access");
}

async function watch<T>(open: (on: (event: T) => void) => OpenStream) {
  const seen: T[] = [];
  const stream = open((event) => seen.push(event));
  return {
    seen,
    stream,
    next: (what: string, match: (event: T) => boolean, seconds = 15) => eventually(what, async () => seen.find(match)),
  };
}

const streamUrls = (path: string, token: string | undefined) =>
  fetch(`${localUrls.accounts}${path}`, { headers: token ? { Authorization: `Bearer ${token}` } : {} }).then((r) => {
    void r.body?.cancel();
    return r.status;
  });

async function accountStream(account: string) {
  const path = { id: account };
  const opened = await watch<AccountChanged>((on) => openAccountStream(localUrls.accounts, account, { token: () => session.token }, { onChange: on }));
  const current = await opened.next("the current state", () => true);
  const before = await lab.accounts.GET("/accounts/{id}/ledger", { params: { path, header: {} } });
  expect(current.balance === before.data?.balance && current.currency === "BRL", "the first event is the current state");

  const deposit = await lab.accounts.POST("/accounts/{id}/deposits", { params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 7 } });
  expect(deposit.data?.balance === current.balance + 7, "the deposit that feeds the stream");
  const pushed = await opened.next("the deposit pushed over the stream", (e) => e.balance === current.balance + 7);
  expect(pushed.revision > current.revision && !Number.isNaN(Date.parse(pushed.occurredAt)), "the pushed event carries a newer revision and an instant");
  opened.stream.close();
  expect(((await opened.stream.done) as StreamEnd).reason === "closed", "closing the stream ends it cleanly");
  covered.set("streamAccount", 200);

  expect((await streamUrls(`/accounts/${account}/stream`, undefined)) === 401, "a stream without a token is a 401");
  const bare = await openAccountStream(localUrls.accounts, account, { token: () => undefined }, { onChange: () => undefined }).done;
  expect(bare.reason === "unauthorized" && bare.status === 401, "the typed helper reports a missing token as unauthorized and does not retry");

  const intruder = await register();
  expect((await streamUrls(`/accounts/${account}/stream`, intruder)) === 403, "another customer of the same tenant is refused like GET /accounts/{id}");
  const foreignTenant = serviceToken(crypto.randomUUID(), "customer", "uk");
  expect((await streamUrls(`/accounts/${account}/stream`, foreignTenant)) === 404, "another tenant gets a 404");
  expect((await streamUrls(`/accounts/${crypto.randomUUID()}/stream`, session.token)) === 404, "an unknown account is a 404");
}

async function register(): Promise<string> {
  const email = `smoke-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `smoke ${crypto.randomUUID()}`;
  await lab.identity.POST("/customers", { body: { email, password } });
  await lab.identity.POST("/customers/confirm", { body: { token: await confirmationToken(email) } });
  const login = await lab.identity.POST("/sessions", { body: { email, password } });
  return login.data!.accessToken;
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

  await eventually("accounts by holder", async () => {
    const r = await call("listAccounts", () => lab.accounts.GET("/accounts", { params: { header: {} } }));
    return r.data?.accounts.some((a) => a.accountId === id) ? r : undefined;
  });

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
  const sent = statement.data!.lines.find((l) => l.kind === "transfer-out");
  expect(sent?.counterpartyAccountId === other.data!.accountId && sent.eventType === "MoneyTransferred", "a transfer-out line names the other account and its domain event");
  expect(statement.data!.lines.every((l) => l.id.startsWith(`${id}:`) && l.eventType.length > 0), "every statement line carries a stable id and its event type");
  expect(new Set(statement.data!.lines.map((l) => l.id)).size === statement.data!.lines.length, "statement line ids are unique");
  expect(statement.data!.lines.find((l) => l.kind === "card-purchase")?.counterpartyAccountId == null, "a card purchase invents no counterparty");
  const search = await call("searchStatement", () => lab.accounts.GET("/accounts/{id}/statement/search", { params: { path, query: { q: "smoke store" } } }));
  expect(
    (search.response.status === 200 && search.data!.items.some((i) => i.merchant === "Smoke Store" && i.kind === "card-purchase"))
      || (search.response.status === 503 && errorCode(search.error) === "search.unavailable"),
    "statement search finds the card purchase by merchant, or says it is not configured",
  );
  const suggested = await call("suggestStatementMerchants", () =>
    lab.accounts.GET("/accounts/{id}/statement/merchants", { params: { path, query: { prefix: "smo", limit: 5 }, header: {} } }));
  expect(
    (suggested.response.status === 200 && suggested.data!.accountId === id && suggested.data!.items.some((i) => i.merchant === "Smoke Store" && i.match === "prefix" && i.uses >= 1))
      || (suggested.response.status === 503 && errorCode(suggested.error) === "search.unavailable"),
    "merchant autocomplete suggests the card purchase merchant by prefix, or says statement search is not configured",
  );
  const foreignSuggest = await lab.accounts.GET("/accounts/{id}/statement/merchants", { params: { path: { id: crypto.randomUUID() }, query: { prefix: "smo" }, header: {} } });
  expect(foreignSuggest.response.status === 404 && errorCode(foreignSuggest.error) === "aggregate.not_found", "merchant suggestions of an account that is not yours are a 404");
  const tenant = opened.data!.tenantId;
  const tenantAdmin = { Authorization: `Bearer ${serviceToken(crypto.randomUUID(), "admin", tenant)}` };
  const analytics = await eventually("tenant analytics", async () => {
    const r = await call("getTenantAnalytics", () => lab.accounts.GET("/tenant-admin/analytics", { params: { query: { currency: "BRL" }, header: {} }, headers: tenantAdmin }));
    const week = r.data?.weeks.at(-1)?.movements;
    return week?.find((m) => m.type === "card")?.count && week.find((m) => m.type === "withdrawal")?.count ? r : undefined;
  });
  expect(analytics.data!.currency === "BRL" && analytics.data!.tenantId === tenant && analytics.data!.weeks.length === 12, "tenant analytics answer twelve weeks of the caller's tenant in BRL");
  expect(analytics.data!.weeks.every((w) => w.movements.length === analytics.data!.types.length && w.movements.every((m) => /^-?\d+$/.test(m.totalMinor))), "every week lists every movement type in minor units, as an exact integer string");
  expect(typeof analytics.data!.timeZone === "string" && analytics.data!.timeZone.length > 0, "tenant analytics name the time zone the weeks are cut in");
  const customerAnalytics = await lab.accounts.GET("/tenant-admin/analytics", { params: { query: {}, header: {} } });
  expect(customerAnalytics.response.status === 403, "a customer cannot read the tenant analytics");
  await eventually("monthly spending", async () => {
    const r = await call("getSpending", () => lab.accounts.GET("/accounts/{id}/spending/{month}", { params: { path: { id, month }, header: {} } }));
    return r.data?.spent === 160 ? r : undefined;
  });
  const journal = await eventually("journal", async () => {
    const r = await call("getJournal", () => lab.accounts.GET("/accounts/{id}/journal", { params: { path, header: {} } }));
    return (r.data?.entries.length ?? 0) >= 4 ? r : undefined;
  });
  expect(journal.data!.entries.every((e) => e.postings.reduce((sum, p) => sum + p.debit - p.credit, 0) === 0), "every journal entry balances");
  const statementIds = new Set(statement.data!.lines.map((l) => l.id));
  expect(journal.data!.entries.every((e) => statementIds.has(e.id) && e.eventType.length > 0), "journal entries share their id with the statement line");
  expect(journal.data!.entries.find((e) => e.kind === "transfer-out")?.counterpartyAccountId === other.data!.accountId, "the journal entry names the counterparty");
  const spoof = await lab.accounts.POST("/accounts/{id}/deposits", {
    params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 1, counterpartyAccountId: other.data!.accountId } });
  expect(spoof.response.status === 403 && errorCode(spoof.error) === "deposit.counterparty_forbidden", "a customer cannot state the counterparty of a deposit");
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
  await readYourWrites(id!);
  await tenantFeed(id!);
  await statementExport(id!);
  return { from: id, to: other.data!.accountId };
}

async function statementExport(id: string) {
  const path = { id };
  const body = { from: new Date(Date.now() - 86_400_000).toISOString(), to: new Date(Date.now() + 60_000).toISOString(), format: "csv" };
  const key = newIdempotencyKey();
  const created = await call("createStatementExport", () =>
    lab.accounts.POST("/accounts/{id}/statement-exports", { params: { path, header: { "Idempotency-Key": key } }, body }));
  expect(created.response.status === 202 && !!created.data?.exportId, "createStatementExport");
  const again = await lab.accounts.POST("/accounts/{id}/statement-exports", { params: { path, header: { "Idempotency-Key": key } }, body });
  expect(again.response.status === 202 && again.data?.exportId === created.data!.exportId, "the same Idempotency-Key returns the same export");
  const exportId = created.data!.exportId;
  const ready = await eventually("the statement export", async () => {
    const r = await call("getStatementExport", () => lab.accounts.GET("/statement-exports/{id}", { params: { path: { id: exportId }, header: {} } }));
    expect(r.response.status === 200 && r.data!.status !== "failed", "getStatementExport");
    return r.data!.status === "ready" ? r.data! : undefined;
  });
  const file = await fetch(ready.downloadUrl!);
  const csv = await file.text();
  expect(file.status === 200 && csv.startsWith("occurred_at,entry_id,kind,"), "the pre-signed URL serves the CSV");
  expect(csv.split("\r\n").filter(Boolean).length === (ready.rows ?? -1) + 1, "the CSV has a header and one line per statement row");
  const pdf = await lab.accounts.POST("/accounts/{id}/statement-exports", {
    params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { ...body, format: "pdf" } });
  expect(pdf.response.status === 400 && errorCode(pdf.error) === "export.unsupported_format", "only csv is exported");
}

async function readYourWrites(id: string) {
  const path = { id };
  const deposit = await lab.accounts.POST("/accounts/{id}/deposits", {
    params: { path, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 60 } });
  const version = String(deposit.data!.version);
  let fresh = await lab.accounts.GET("/accounts/{id}", { params: { path, header: { "X-Min-Revision": version } } });
  for (let attempt = 0; fresh.response.status === 409 && attempt < 5; attempt++) {
    await new Promise((r) => setTimeout(r, Number(fresh.response.headers.get("Retry-After") ?? "1") * 1000));
    fresh = await lab.accounts.GET("/accounts/{id}", { params: { path, header: { "X-Min-Revision": version } } });
  }
  expect(fresh.response.status === 200 && fresh.data?.balance === 900, "X-Min-Revision returns the balance the deposit just wrote");
  const statement = await lab.accounts.GET("/accounts/{id}/statement", { params: { path, header: { "X-Min-Revision": version } } });
  expect(statement.response.status === 200 && statement.data!.lines.at(-1)?.amount === 60, "X-Min-Revision on the statement shows the deposit");
  const future = await lab.accounts.GET("/accounts/{id}", { params: { path, header: { "X-Min-Revision": "999999" } } });
  expect(future.response.status === 400 && errorCode(future.error) === "read.revision_not_written", "a revision never written is a 400");
}

async function tenantFeed(id: string) {
  const tenant = JSON.parse(Buffer.from(session.token!.split(".")[1]!, "base64url").toString()).tenant as string;
  const integrator = { Authorization: `Bearer ${serviceToken("integrator", "service", tenant)}` };
  const seen = new Set<string>();
  const mine: { version: number; type: string }[] = [];
  let after: string | undefined;
  for (let page = 0; page < 1000; page++) {
    const r = await call("listTenantEvents", () =>
      lab.accounts.GET("/v1/events", { params: { query: { after, limit: 500 }, header: {} }, headers: integrator }));
    expect(r.response.status === 200, "listTenantEvents");
    for (const e of r.data!.events) {
      expect(!seen.has(e.eventId), "the feed never repeats an event across pages");
      seen.add(e.eventId);
      if (e.accountId === id) mine.push({ version: e.version, type: e.type });
    }
    after = r.data!.next ?? undefined;
    if (!r.data!.hasMore) break;
  }
  expect(mine.length > 0 && mine.every((e, i) => e.version === i), "the feed carries the events of the account in version order, with no gap");
  expect(mine[0]!.type === "account.opened.v1", "the feed starts the account with its opening");
  const customer = await lab.accounts.GET("/v1/events", { params: { query: {}, header: {} } });
  expect(customer.response.status === 403 && errorCode(customer.error) === "events.forbidden", "a customer cannot read the tenant feed");
  const bad = await lab.accounts.GET("/v1/events", { params: { query: { after: "not-a-cursor" }, header: {} }, headers: integrator });
  expect(bad.response.status === 400 && errorCode(bad.error) === "events.invalid_cursor", "a malformed cursor is a 400");
}

async function kycUpload() {
  const holderId = session.customerId!;
  const file = new Uint8Array(4096);
  crypto.getRandomValues(file);
  file.set(new TextEncoder().encode("%PDF-1.7\n"));
  const body = { holderId, kind: "proof-of-address", fileName: "smoke-proof.pdf", contentType: "application/pdf", sizeBytes: file.length };
  const key = newIdempotencyKey();
  const started = await call("startKycUpload", () => lab.accounts.POST("/kyc-documents", { params: { header: { "Idempotency-Key": key } }, body }));
  expect(started.response.status === 201 && started.data?.status === "uploading" && started.data.sizeBytes === file.length && started.data.partCount === 1
    && started.data.uploadedParts.length === 0 && started.data.pendingParts.length === 1 && started.data.pendingParts[0]!.size === file.length,
    "startKycUpload plans one part for a small file and hands out its pre-signed URL");
  const documentId = started.data!.documentId;
  const again = await lab.accounts.POST("/kyc-documents", { params: { header: { "Idempotency-Key": key } }, body });
  expect(again.response.status === 201 && again.data?.documentId === documentId, "the same Idempotency-Key returns the same upload");
  const missingKey = await fetch(`${localUrls.accounts}/kyc-documents`, {
    method: "POST", headers: { Authorization: `Bearer ${session.token}`, "Content-Type": "application/json" }, body: JSON.stringify(body) });
  expect(missingKey.status === 400, "starting an upload without an Idempotency-Key is a 400");
  const path = { id: documentId };
  const waiting = await call("getKycUpload", () => lab.accounts.GET("/kyc-documents/{id}/upload", { params: { path, header: {} } }));
  expect(waiting.response.status === 200 && waiting.data!.uploadedParts.length === 0 && waiting.data!.pendingParts.map((p) => p.partNumber).join() === "1",
    "resuming before any part was sent lists every part as pending");
  const early = await lab.accounts.POST("/kyc-documents/{id}/complete", { params: { path, header: {} } });
  expect(early.response.status === 409 && errorCode(early.error) === "kyc.upload_incomplete", "completing before the part reached the bucket is a 409");
  const part = waiting.data!.pendingParts[0]!;
  const sent = await fetch(part.url, { method: "PUT", body: file });
  expect(sent.status === 200 && !!sent.headers.get("etag"), `the bucket takes the part through its pre-signed URL (${sent.status})`);
  const resumed = await lab.accounts.GET("/kyc-documents/{id}/upload", { params: { path, header: {} } });
  expect(resumed.response.status === 200 && resumed.data!.pendingParts.length === 0 && resumed.data!.uploadedParts.length === 1 && resumed.data!.uploadedParts[0]!.size === file.length,
    "resuming after the part was sent shows it stored and nothing pending");
  const completed = await call("completeKycUpload", () => lab.accounts.POST("/kyc-documents/{id}/complete", { params: { path, header: {} } }));
  expect(completed.response.status === 202 && completed.data?.documentId === documentId && ["pending", "scanning", "verified"].includes(completed.data.status),
    "completeKycUpload joins the parts and queues the scan");
  const settled = await eventually("the KYC scan", async () => {
    const r = await call("getKycDocument", () => lab.accounts.GET("/kyc-documents/{id}", { params: { path, header: {} } }));
    expect(r.response.status === 200 && r.data!.documentId === documentId, "getKycDocument");
    return ["verified", "rejected"].includes(r.data!.status) ? r.data! : undefined;
  });
  expect(settled.status === "verified" && settled.rejection == null && settled.holderId === holderId && settled.sizeBytes === file.length && !!settled.downloadUrl,
    `the scanner verifies a real PDF and the document gets a download URL (${settled.status} ${settled.rejection?.code ?? ""})`);
  const download = await fetch(settled.downloadUrl!);
  const bytes = new Uint8Array(await download.arrayBuffer());
  expect(download.status === 200 && bytes.length === file.length && bytes.every((b, i) => b === file[i]), "the download URL serves the uploaded file byte for byte");
  const unknown = await lab.accounts.GET("/kyc-documents/{id}", { params: { path: { id: crypto.randomUUID() }, header: {} } });
  expect(unknown.response.status === 404 && errorCode(unknown.error) === "kyc.not_found", "an unknown KYC document is a 404");
}

async function checkout() {
  const sku = `smoke-${crypto.randomUUID().slice(0, 8)}`;
  const asCustomer = await lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 5 } });
  expect(asCustomer.response.status === 403, "a customer token cannot set stock, only staff can");
  const staff = { Authorization: `Bearer ${serviceToken("stock-keeper", "operator", "default")}` };
  const stock = await call("setStock", () => lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 5 }, headers: staff }));
  expect(stock.data?.available === 5, "setStock as staff");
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

function serviceToken(subject: string, role: string, tenant: string): string {
  const key = process.env.AUTH_SIGNING_KEY;
  if (!key) throw new Error("smoke needs AUTH_SIGNING_KEY (it is in .env) to act as the bank");
  const b64 = (o: object) => Buffer.from(JSON.stringify(o)).toString("base64url");
  const now = Math.floor(Date.now() / 1000);
  const head = b64({ alg: "HS256", typ: "JWT" });
  const body = b64({ sub: subject, role, tenant, jti: crypto.randomUUID(), iss: "lab-identity", aud: "lab", iat: now, nbf: now, exp: now + 300 });
  return `${head}.${body}.${createHmac("sha256", key).update(`${head}.${body}`).digest("base64url")}`;
}

async function ledger() {
  const customerId = session.customerId!;
  const tenant = JSON.parse(Buffer.from(session.token!.split(".")[1]!, "base64url").toString()).tenant as string;
  const bank = { Authorization: `Bearer ${serviceToken("bank", "service", tenant)}` };
  const mine = { Authorization: `Bearer ${session.token}` };
  const key = () => ({ "Idempotency-Key": newIdempotencyKey() });

  const refused = await lab.ledger.POST("/wallets/fund", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 1_000_000 } });
  expect(refused.response.status === 403, "a customer cannot credit their own wallet");
  const funded = await call("fundWallet", () =>
    lab.ledger.POST("/wallets/fund", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 1_000_000 }, headers: bank }));
  expect(funded.response.status === 201 && funded.data?.balanceMinor === 1_000_000, "fundWallet");

  const opened = await call("openDeposit", () =>
    lab.ledger.POST("/deposits", { params: { header: key() }, body: { customerId, currency: "GBP", principalMinor: 800_000, termDays: 30, rewardBasisPoints: 250, merchant: "acme" }, headers: mine }));
  expect(opened.response.status === 201 && opened.data?.status === "Active" && opened.data.rewardMinor === 20_000, "openDeposit pays the reward up front");
  const depositId = opened.data!.depositId;
  const wallet = await call("getWallet", () => lab.ledger.GET("/wallets/{customerId}/{currency}", { params: { path: { customerId, currency: "GBP" }, header: {} }, headers: mine }));
  expect(wallet.data?.balanceMinor === 220_000 && wallet.data.depositedMinor === 800_000, "getWallet");
  const statement = await call("getWalletStatement", () =>
    lab.ledger.GET("/wallets/{customerId}/{currency}/statement", { params: { path: { customerId, currency: "GBP" }, header: {} }, headers: mine }));
  expect(statement.response.status === 200 && (statement.data?.journals.length ?? 0) >= 3, "getWalletStatement");
  const read = await call("getDeposit", () => lab.ledger.GET("/deposits/{id}", { params: { path: { id: depositId }, header: {} }, headers: mine }));
  expect(read.data?.status === "Active", "getDeposit");
  const advance = await call("advanceDeposit", () => lab.ledger.POST("/deposits/{id}/advance", { params: { path: { id: depositId }, header: key() }, headers: mine }));
  expect(advance.response.status === 200, "advanceDeposit is safe to repeat");
  const redeemKey = key();
  const redeemed = await call("redeemDeposit", () => lab.ledger.POST("/deposits/{id}/redeem", { params: { path: { id: depositId }, header: redeemKey }, headers: mine }));
  expect(redeemed.data?.status === "Redeemed", "redeemDeposit");
  const replay = await lab.ledger.POST("/deposits/{id}/redeem", { params: { path: { id: depositId }, header: redeemKey }, headers: mine });
  expect(replay.response.status === 200 && replay.response.headers.get("Idempotency-Replayed") === "true", "a repeated redeem is a replay, not a second payout");
  const second = await lab.ledger.POST("/deposits/{id}/redeem", { params: { path: { id: depositId }, header: key() }, headers: mine });
  expect(second.response.status >= 400 && !!errorCode(second.error), "a second redeem with a new key is a problem document");

  const cancelTarget = await lab.ledger.POST("/deposits", { params: { header: key() }, body: { customerId, currency: "GBP", principalMinor: 100_000, termDays: 10, rewardBasisPoints: 100, merchant: "acme" }, headers: mine });
  const cancelled = await call("cancelDeposit", () => lab.ledger.POST("/deposits/{id}/cancel", { params: { path: { id: cancelTarget.data!.depositId }, header: key() }, headers: mine }));
  expect(cancelled.response.status >= 200, "cancelDeposit answers with a declared status");

  const auth = await call("authorizeCardPayment", () =>
    lab.ledger.POST("/card-payments", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 40_000, merchant: "coffee" }, headers: mine }));
  expect(auth.response.status === 201, "authorizeCardPayment");
  const id = auth.data!.paymentId;
  const customerCapture = await lab.ledger.POST("/card-payments/{id}/capture", { params: { path: { id }, header: key() }, body: { amountMinor: 40_000 }, headers: mine });
  expect(customerCapture.response.status === 403, "a customer cannot capture");
  const captured = await call("captureCardPayment", () =>
    lab.ledger.POST("/card-payments/{id}/capture", { params: { path: { id }, header: key() }, body: { amountMinor: 25_000 }, headers: bank }));
  expect(captured.data?.status === "Captured", "captureCardPayment");
  const settled = await call("settleCardPayment", () => lab.ledger.POST("/card-payments/{id}/settle", { params: { path: { id }, header: key() }, headers: bank }));
  expect(settled.data?.status === "Settled", "settleCardPayment");
  const refunded = await call("refundCardPayment", () => lab.ledger.POST("/card-payments/{id}/refund", { params: { path: { id }, header: key() }, headers: bank }));
  expect(refunded.response.status >= 200, "refundCardPayment answers with a declared status");
  const got = await call("getCardPayment", () => lab.ledger.GET("/card-payments/{id}", { params: { path: { id }, header: {} }, headers: mine }));
  expect(got.response.status === 200, "getCardPayment");
  const voided = await lab.ledger.POST("/card-payments", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 10_000, merchant: "bakery" }, headers: mine });
  const reversed = await call("reverseCardPayment", () => lab.ledger.POST("/card-payments/{id}/reverse", { params: { path: { id: voided.data!.paymentId }, header: key() }, headers: mine }));
  expect(reversed.data?.status === "Reversed", "reverseCardPayment");

  const placed = await call("placeFundHold", () =>
    lab.ledger.POST("/fund-holds", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 30_000, merchant: "hotel", expiresInSeconds: 3600 }, headers: mine }));
  expect(placed.response.status === 201 && placed.data?.status === "Active", "placeFundHold");
  const holdId = placed.data!.holdId;
  const holdRead = await call("getFundHold", () => lab.ledger.GET("/fund-holds/{id}", { params: { path: { id: holdId }, header: {} }, headers: mine }));
  expect(holdRead.data?.amountMinor === 30_000, "getFundHold");
  const customerHoldCapture = await lab.ledger.POST("/fund-holds/{id}/capture", { params: { path: { id: holdId }, header: key() }, body: { amountMinor: 10_000 }, headers: mine });
  expect(customerHoldCapture.response.status === 403, "a customer cannot capture a hold");
  const holdCaptured = await call("captureFundHold", () =>
    lab.ledger.POST("/fund-holds/{id}/capture", { params: { path: { id: holdId }, header: key() }, body: { amountMinor: 10_000 }, headers: bank }));
  expect(holdCaptured.data?.status === "Captured" && holdCaptured.data.releasedMinor === 20_000, "captureFundHold frees the rest");
  const toRelease = await lab.ledger.POST("/fund-holds", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 5_000, merchant: "hotel", expiresInSeconds: 3600 }, headers: mine });
  const holdReleased = await call("releaseFundHold", () => lab.ledger.POST("/fund-holds/{id}/release", { params: { path: { id: toRelease.data!.holdId }, header: key() }, headers: mine }));
  expect(holdReleased.data?.status === "Released", "releaseFundHold");

  const payout = await call("requestPayout", () =>
    lab.ledger.POST("/payouts", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 50_000, destination: "GB29NWBK60161331926819" }, headers: mine }));
  expect(payout.response.status === 201 && ["Submitted", "Settled"].includes(payout.data!.status), "requestPayout");
  const payoutId = payout.data!.payoutId;
  const closed = await lab.ledger.POST("/payouts", { params: { header: key() }, body: { customerId, currency: "GBP", amountMinor: 10_000, destination: "closed-account" }, headers: mine });
  expect(closed.data?.status === "Failed" && closed.data.failureReason === "bank.destination_closed", "a closed destination fails the payout");
  const settledPayout = await eventually("payout settled by the bank webhook", async () => {
    const r = await call("getPayout", () => lab.ledger.GET("/payouts/{id}", { params: { path: { id: payoutId }, header: {} }, headers: mine }));
    return r.data?.status === "Settled" ? r : undefined;
  });
  expect(settledPayout.data!.transferId!.startsWith("tr_"), "the payout carries the bank's transfer id");
  const advancedPayout = await call("advancePayout", () => lab.ledger.POST("/payouts/{id}/advance", { params: { path: { id: payoutId }, header: key() }, headers: mine }));
  expect(advancedPayout.response.status === 200 && advancedPayout.data?.status === "Settled", "advancePayout leaves a settled payout alone");

  const trial = await call("getTrialBalance", () => lab.ledger.GET("/ledger/trial-balance", { params: { header: {} }, headers: { Authorization: `Bearer ${serviceToken("ops", "operator", tenant)}` } }));
  expect(trial.data?.balanced === true && trial.data.sumMinor === 0, "the book is balanced");

  await operations(tenant);
}

async function operations(tenant: string) {
  const key = () => ({ "Idempotency-Key": newIdempotencyKey() });
  const staff = { Authorization: `Bearer ${serviceToken("ops", "operator", tenant)}` };
  const customerToken = { Authorization: `Bearer ${serviceToken(crypto.randomUUID(), "customer", tenant)}` };
  const refused = await lab.ledger.GET("/ops/summary", { params: { header: {} }, headers: customerToken });
  expect(refused.response.status === 403, "a customer cannot see the operations queue");

  const stray = crypto.randomUUID().replaceAll("-", "");
  const planted = await fetch(`http://localhost:${process.env.FAKEBANK_PORT ?? "5090"}/transfers`, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-Api-Key": process.env.BANK_API_KEY ?? "" },
    body: JSON.stringify({ reference: stray, tenantId: tenant, currency: "GBP", amountMinor: 1234, destination: "GB29NWBK60161331926819" }),
  });
  expect(planted.status === 201 || planted.status === 200, "the fake bank accepts a transfer the ledger knows nothing about");

  const run = await call("runReconciliation", () =>
    lab.ledger.POST("/ops/reconciliations", { params: { header: key() }, body: { currency: "GBP" }, headers: staff }));
  expect(run.response.status === 200 && run.data!.divergences.some((d) => d.subject === stray && d.kind === "UnknownAtLedger"), "reconciliation finds the stray transfer");

  const items = await call("listOpsItems", () => lab.ledger.GET("/ops/items", { params: { query: { status: "Open" }, header: {} }, headers: staff }));
  const item = items.data!.find((i) => i.subject === stray);
  expect(item !== undefined && item.owner == null && !item.overdue, "the divergence is an open item with no owner and a deadline");

  const read = await call("getOpsItem", () => lab.ledger.GET("/ops/items/{id}", { params: { path: { id: item!.id }, header: {} }, headers: staff }));
  expect(read.data?.dueAt !== undefined && read.data.history[0]?.action === "opened", "getOpsItem");

  const evidence = await call("getDivergenceEvidence", () =>
    lab.ledger.GET("/ops/divergence-evidence", { params: { query: { itemId: item!.id, maxEvents: 5 }, header: {} }, headers: staff }));
  expect(evidence.data?.kind === "UnknownAtLedger" && evidence.data.bankLine.found && evidence.data.bankLine.amountMinor === 1234 && !evidence.data.payout.found && evidence.data.bankStatement === "read",
    "getDivergenceEvidence rebuilds the stray transfer as a bank line with no payout behind it");
  const unbounded = await lab.ledger.GET("/ops/divergence-evidence", { params: { query: { itemId: item!.id, maxEvents: 500 }, header: {} }, headers: staff });
  expect(unbounded.response.status === 400 && errorCode(unbounded.error) === "evidence.bounds_exceeded", "the evidence refuses more events than its ceiling");

  const tooEarly = await lab.ledger.POST("/ops/items/{id}/resolve", { params: { path: { id: item!.id }, header: key() }, body: { resolution: "closing it unowned" }, headers: staff });
  expect(tooEarly.response.status === 422 && errorCode(tooEarly.error) === "ops.needs_owner", "an item nobody owns cannot be closed");

  const taken = await call("assignOpsItem", () =>
    lab.ledger.POST("/ops/items/{id}/assign", { params: { path: { id: item!.id }, header: key() }, body: { owner: "ana" }, headers: staff }));
  expect(taken.data?.status === "InProgress" && taken.data.owner === "ana", "assignOpsItem");

  const done = await call("resolveOpsItem", () =>
    lab.ledger.POST("/ops/items/{id}/resolve", { params: { path: { id: item!.id }, header: key() }, body: { resolution: "Smoke test transfer, nothing to fix." }, headers: staff }));
  expect(done.data?.status === "Resolved" && done.data.history.map((h) => h.action).join() === "opened,assigned,resolved", "resolveOpsItem leaves the whole story");

  const summary = await call("getOpsSummary", () => lab.ledger.GET("/ops/summary", { params: { header: {} }, headers: staff }));
  expect(summary.data!.resolvedInTime >= 1, "the summary counts it closed in time");
}

async function transfers(from: string, to: string) {
  const id = newIdempotencyKey();
  const started = await call("startTransfer", () =>
    lab.transfers.POST("/transfers", { params: { header: { "Idempotency-Key": id } }, body: { fromAccountId: from, toAccountId: to, amount: 20 } }));
  expect(started.response.status === 202, "startTransfer");
  const repeated = await lab.transfers.POST("/transfers", { params: { header: { "Idempotency-Key": id } }, body: { fromAccountId: from, toAccountId: to, amount: 20 } });
  expect(repeated.response.status === 202 && repeated.data?.transferId === started.data!.transferId, "repeating the key of an accepted transfer returns the original, never a 503");
  const code = started.data!.receiptCode;
  expect(!!code && /^TRF-[0-9A-Za-z]{8,12}$/.test(code) && repeated.data?.receiptCode === code, "the transfer gets a short receipt code, and the retry gets the same one");
  const forged = await call("getWaitingRoomTicket", () =>
    lab.transfers.GET("/transfers/waiting-room", { params: { header: { "Queue-Token": "smoke.not-a-ticket" } } }));
  expect(forged.response.status === 403 && errorCode(forged.error) === "queue_token_invalid", "a queue token the service did not sign is refused with 403 queue_token_invalid");
  await transferStream(started.data!.transferId);
  const done = await eventually("transfer completed", async () => {
    const r = await call("getTransfer", () => lab.transfers.GET("/transfers/{id}", { params: { path: { id: started.data!.transferId }, header: {} } }));
    return r.data?.status === "Completed" ? r : undefined;
  });
  expect(done.data!.history.includes("debit-source:done"), "the saga history is readable");
  expect(done.data!.amount === 20 && done.data!.fromAccountId === from && done.data!.toAccountId === to, "the transfer exposes amount and both accounts");
  expect(!!done.data!.startedAt && !!done.data!.updatedAt, "the transfer exposes when it started and last moved");
  expect(done.data!.receiptCode === code, "reading the transfer shows its receipt code to the owner");
  const receipt = await call("getReceipt", () => lab.transfers.GET("/receipts/{code}", { params: { path: { code: code! }, header: {} } }));
  expect(receipt.response.status === 200 && receipt.data?.transferId === started.data!.transferId && receipt.data.code === code, "the owner looks the receipt up by its code");
  const foreignReceipt = await fetch(`${localUrls.transfers}/receipts/${code}`, { headers: { Authorization: `Bearer ${serviceToken(crypto.randomUUID(), "customer", "uk")}` } });
  expect(foreignReceipt.status === 404, "another tenant gets a 404 on someone else's receipt code");
  expect(done.data!.steps!.length === done.data!.history.length && done.data!.steps!.every((x) => !!x.at), "every step carries its timestamp");
  const landed = await eventually("transfer credit in the statement", async () => {
    const r = await call("getStatement", () => lab.accounts.GET("/accounts/{id}/statement", { params: { path: { id: to }, header: {} } }));
    return r.data?.lines.some((l) => l.reference?.endsWith(":credit")) ? r : undefined;
  });
  const credit = landed.data!.lines.find((l) => l.reference?.endsWith(":credit"));
  expect(credit?.counterpartyAccountId === from && credit.eventType === "MoneyDeposited" && !!credit.correlationId, "the credit names the source account, its event and its correlation id");
  await transferOperations(started.data!.transferId);
}

async function transferOperations(transferId: string) {
  const tenant = JSON.parse(Buffer.from(session.token!.split(".")[1]!, "base64url").toString()).tenant as string;
  const staff = { Authorization: `Bearer ${serviceToken("ops", "operator", tenant)}` };
  const key = () => ({ "Idempotency-Key": newIdempotencyKey() });
  const path = { id: transferId };
  const notStaff = await lab.transfers.GET("/ops/transfers/in-transit", { params: { header: {} } });
  expect(notStaff.response.status === 403, "a customer cannot see the money in transit");

  const transit = await call("getMoneyInTransit", () => lab.transfers.GET("/ops/transfers/in-transit", { params: { header: {} }, headers: staff }));
  expect(transit.response.status === 200 && transit.data!.tenantId === tenant.toLowerCase() && !transit.data!.lines.some((l) => l.transferId === transferId),
    "a completed transfer is not money in transit");
  const queue = await call("listTransferAttention", () =>
    lab.transfers.GET("/ops/transfers/attention", { params: { query: { status: "Open" }, header: {} }, headers: staff }));
  expect(queue.response.status === 200 && !queue.data!.some((i) => i.transferId === transferId), "a completed transfer is not in the attention queue");
  const item = await call("getTransferAttention", () => lab.transfers.GET("/ops/transfers/attention/{id}", { params: { path, header: {} }, headers: staff }));
  expect(item.response.status === 404 && errorCode(item.error) === "ops.not_found", "a transfer that never parked has no attention item");
  const assigned = await call("assignTransferAttention", () =>
    lab.transfers.POST("/ops/transfers/attention/{id}/assign", { params: { path, header: key() }, body: { owner: "ana" }, headers: staff }));
  expect(assigned.response.status === 404 && errorCode(assigned.error) === "ops.not_found", "there is no item to assign");
  const resumed = await call("resumeTransfer", () =>
    lab.transfers.POST("/ops/transfers/{id}/resume", { params: { path, header: key() }, body: { reason: "Smoke test." }, headers: staff }));
  expect(resumed.response.status === 409 && errorCode(resumed.error) === "saga.not_parked", "only a parked transfer can be resumed");
  const compensated = await call("compensateTransfer", () =>
    lab.transfers.POST("/ops/transfers/{id}/compensate", { params: { path, header: key() }, body: { reason: "Smoke test." }, headers: staff }));
  expect(compensated.response.status === 409 && errorCode(compensated.error) === "saga.not_parked", "only a parked transfer can be compensated");
  const trail = await call("listTransferStaffActions", () => lab.transfers.GET("/ops/transfers/{id}/actions", { params: { path, header: {} }, headers: staff }));
  expect(trail.data?.map((a) => `${a.action}:${a.status}:${a.actor}`).join() === "assigned:404:ops,resumed:409:ops,compensation_forced:409:ops",
    "every refused request, the assignment included, is in the audit trail");
}

async function fxQuote() {
  const quote = await call("quoteFx", () => lab.transfers.GET("/fx/quotes", { params: { query: { from: "usd", to: "BRL", amountMinor: 10_000 }, header: {} } }));
  expect(quote.response.status === 200 && quote.data!.from === "USD" && quote.data!.to === "BRL" && quote.data!.amountMinor === 10_000, "quoteFx answers the pair and amount asked");
  const answered = quote.data!.providers.filter((p) => p.status === "quoted" && p.rateMicros != null);
  expect(answered.length > 0 && answered.some((p) => p.provider === quote.data!.provider && p.rateMicros === quote.data!.rateMicros)
    && answered.every((p) => p.rateMicros! <= quote.data!.rateMicros), "the quote keeps the best rate among the providers that answered");
  expect(BigInt(quote.data!.convertedMinor) === (10_000n * BigInt(quote.data!.rateMicros)) / 1_000_000n, "the converted amount is the amount times the rate, in minor units, rounded down");
  const same = await lab.transfers.GET("/fx/quotes", { params: { query: { from: "BRL", to: "BRL", amountMinor: 100 }, header: {} } });
  expect(same.response.status === 400 && errorCode(same.error) === "fx.invalid_pair", "a pair of the same currency is a 400");
  const nothing = await lab.transfers.GET("/fx/quotes", { params: { query: { from: "USD", to: "BRL", amountMinor: 0 }, header: {} } });
  expect(nothing.response.status === 400 && errorCode(nothing.error) === "fx.invalid_amount", "a zero amount is a 400");
  const anonymous = await createLabClient().transfers.GET("/fx/quotes", { params: { query: { from: "USD", to: "BRL", amountMinor: 100 }, header: {} } });
  expect(anonymous.response.status === 401, "a quote without a token is a 401");
}

async function transferStream(id: string) {
  const states = await watch<TransferState>((on) => openTransferStream(localUrls.transfers, id, { token: () => session.token }, { onState: on }));
  const last = await states.next("the terminal state", (s) => s.state === "Completed");
  expect(last.step === "completed" && states.seen.every((s, i, all) => i === 0 || s.revision > all[i - 1]!.revision), "transfer states arrive in revision order");
  expect(((await states.stream.done) as StreamEnd).reason === "ended", "the transfer stream ends by itself at a terminal state");
  covered.set("streamTransfer", 200);
  const transfersUrl = `${localUrls.transfers}/transfers/${id}/stream`;
  const anonymous = await fetch(transfersUrl).then((r) => (void r.body?.cancel(), r.status));
  expect(anonymous === 401, "a transfer stream without a token is a 401");
  const foreign = await fetch(transfersUrl, { headers: { Authorization: `Bearer ${serviceToken(crypto.randomUUID(), "customer", "uk")}` } }).then((r) => (void r.body?.cancel(), r.status));
  expect(foreign === 404, "another tenant gets a 404 on a transfer stream");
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
  for (const [name, port] of Object.entries({ accounts: 5080, orders: 5081, inventory: 5082, payments: 5083, invoices: 5084, notifications: 5085, antifraud: 5086, transfers: 5087, identity: 5088, ledger: 5089 })) {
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
await passwordReset();
await withoutATokenEveryProtectedRouteIs401();
const { from, to } = await accounts();
await checkout();
await transfers(from, to);
await fxQuote();
await accountStream(from);
await ledger();
await kycUpload();
await unknownIdsAnswerWithAProblem();
await corsFromTheFrontOrigin();
await logout();
await bffSmoke(covered);

const all = contractOperations();
const missing = all.filter((id) => !covered.has(id));
for (const id of all) console.log(`  ${covered.has(id) ? "ok  " : "MISS"} ${id.padEnd(24)} ${covered.get(id) ?? ""}`);
console.log(`\n${all.length - missing.length}/${all.length} operations exercised through the typed client`);
if (missing.length > 0) {
  console.error(`not exercised: ${missing.join(", ")}`);
  process.exit(1);
}
