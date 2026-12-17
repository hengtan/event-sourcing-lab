import { expect, test as base, type Page } from "@playwright/test";
import { ORIGIN, registerAndSignIn, sameSiteHeaders, throughBff, type User } from "./bff";

const test = base.extend<{ user: User }>({
  user: async ({ page }, use) => use(await registerAndSignIn(page, "bff")),
});

const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

const looksLikeToken = /eyJ[A-Za-z0-9_-]{10,}/;

async function signedInPage(page: Page, user: User): Promise<void> {
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  void user;
}

test("document.cookie does not hold the session, and the cookie that does is HttpOnly, SameSite=Strict, Path=/ and host-only", async ({ page, user }) => {
  await signedInPage(page, user);

  expect(await page.evaluate(() => document.cookie)).toBe("");
  const cookie = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"));
  expect(cookie).toBeDefined();
  expect(cookie).toMatchObject({ httpOnly: true, sameSite: "Strict", path: "/", expires: -1 });
  expect(cookie!.domain).toBe("localhost");
  expect(cookie!.value).toMatch(/^[A-Za-z0-9_-]{43}$/);
});

test("storage holds no token and nothing that identifies the session", async ({ page, user }) => {
  await signedInPage(page, user);
  await page.goto("/#/transfers");
  await page.reload();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();

  const cookie = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!;
  const dump = await page.evaluate(() => JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } }));
  expect(dump).not.toMatch(looksLikeToken);
  expect(dump).not.toContain(cookie.value);
  expect(dump).not.toMatch(/refresh|access_?token|bearer/i);
  expect(await page.evaluate(() => Object.keys(sessionStorage).sort())).not.toContain("lab.session");
});

test("no request the page makes carries an Authorization header, and every call goes to its own origin", async ({ page, user }) => {
  const seen: { url: string; auth: string | undefined; method: string; csrf: string | undefined }[] = [];
  page.on("request", (r) => seen.push({ url: r.url(), auth: r.headers().authorization, method: r.method(), csrf: r.headers()["x-lab-csrf"] }));

  await signedInPage(page, user);
  await page.goto("/#/orders");
  const written = page.waitForResponse((r) => r.url().includes("/api/inventory/") && r.request().method() !== "GET");
  await page.getByRole("button", { name: "Repor estoque (10)" }).click();
  expect((await written).status(), "the customer's cookie reaches the inventory, which refuses a staff write").toBe(403);
  await page.goto("/#/");
  await page.waitForTimeout(500);

  const api = seen.filter((r) => /\/(api|bff)\//.test(r.url));
  expect(api.length).toBeGreaterThan(0);
  expect(seen.filter((r) => r.auth !== undefined)).toEqual([]);
  expect(seen.filter((r) => new URL(r.url).origin !== ORIGIN && !r.url.startsWith("data:") && !r.url.startsWith("blob:"))).toEqual([]);
  expect(api.filter((r) => !["GET", "HEAD", "OPTIONS"].includes(r.method) && r.csrf !== "1"), "every unsafe call carries the CSRF header").toEqual([]);
});

test("a forged POST is refused: wrong Origin, missing header, and a cross-site page gets no cookie to ride on", async ({ page, user, playwright }) => {
  await signedInPage(page, user);
  const mine = throughBff(page.request);
  const opened = await mine.post("/api/accounts/accounts", { headers: key(), data: { holderId: (await (await mine.get("/bff/session")).json()).customerId, currency: "BRL" } });
  const id = (await opened.json()).accountId as string;
  const cookie = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!;
  const withCookie = await playwright.request.newContext({ baseURL: ORIGIN, extraHTTPHeaders: { Cookie: `${cookie.name}=${cookie.value}` } });
  const deposit = `/api/accounts/accounts/${id}/deposits`;

  const foreign = await withCookie.post(deposit, { headers: { ...key(), "X-Lab-Csrf": "1", Origin: "http://evil.example" }, data: { amount: 99 } });
  expect(foreign.status()).toBe(403);
  expect((await foreign.json()).title).toBe("csrf.rejected");
  const noHeader = await withCookie.post(deposit, { headers: { ...key(), Origin: ORIGIN }, data: { amount: 99 } });
  expect(noHeader.status()).toBe(403);
  const noOrigin = await withCookie.post(deposit, { headers: { ...key(), "X-Lab-Csrf": "1" }, data: { amount: 99 } });
  expect(noOrigin.status()).toBe(403);
  const allowed = await withCookie.post(deposit, { headers: { ...key(), ...sameSiteHeaders }, data: { amount: 5 } });
  expect(allowed.status()).toBe(200);
  await withCookie.dispose();

  const attacker = await page.context().newPage();
  const sent: { origin: string | undefined; cookie: string | undefined; csrf: string | undefined }[] = [];
  attacker.on("request", (r) => {
    if (r.url().includes("/deposits")) sent.push({ origin: r.headers().origin, cookie: r.headers().cookie, csrf: r.headers()["x-lab-csrf"] });
  });
  await attacker.route("http://evil.test/", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>evil</title>" }));
  await attacker.goto("http://evil.test/");
  await attacker.evaluate(async (url) => {
    await fetch(url, { method: "POST", mode: "no-cors", credentials: "include", headers: { "Content-Type": "text/plain" }, body: JSON.stringify({ amount: 99 }) }).catch(() => undefined);
  }, `http://localhost:5173${deposit}`);
  await attacker.waitForTimeout(500);
  expect(sent, "the forged request left the attacker page").toEqual([{ origin: "http://evil.test", cookie: undefined, csrf: undefined }]);
  await attacker.close();

  const balance = await (await mine.get(`/api/accounts/accounts/${id}/ledger`)).json();
  expect(balance.balance, "only the legitimate deposit landed").toBe(5);
});

test("reloading keeps the session", async ({ page, user }) => {
  await signedInPage(page, user);
  const before = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!.value;
  await page.reload();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Entrar" })).toHaveCount(0);
  expect((await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!.value, "reading the session does not change its id").toBe(before);
});

test("logging out kills the session on the server: the same cookie is refused afterwards", async ({ page, user, playwright }) => {
  await signedInPage(page, user);
  const cookie = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!;
  const replay = await playwright.request.newContext({ baseURL: ORIGIN, extraHTTPHeaders: { ...sameSiteHeaders, Cookie: `${cookie.name}=${cookie.value}` } });
  expect((await replay.get("/api/accounts/accounts")).status()).toBe(200);

  await page.getByRole("button", { name: /^Menu de / }).click();
  await page.getByRole("menuitem", { name: "Sair" }).click();
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();

  const after = await replay.get("/api/accounts/accounts");
  expect(after.status()).toBe(401);
  expect((await after.json()).title).toBe("session.expired");
  expect((await replay.get("/bff/session")).status()).toBe(401);
  expect((await page.context().cookies()).find((c) => c.name.endsWith("lab_session")), "the browser dropped the cookie").toBeUndefined();
  await replay.dispose();
});

test("signing in again after a logout gets a new session id, so an id seen earlier is never reused", async ({ page, user }) => {
  await signedInPage(page, user);
  const first = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!.value;
  await page.getByRole("button", { name: /^Menu de / }).click();
  await page.getByRole("menuitem", { name: "Sair" }).click();
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  await page.getByLabel("E-mail").fill(user.email);
  await page.getByLabel("Senha").fill(user.password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  const second = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!.value;
  expect(second).not.toBe(first);
});
