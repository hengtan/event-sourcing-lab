import { expect, test as base, type APIRequestContext, type Page } from "@playwright/test";
import { execFileSync } from "node:child_process";
import { setting, sameSiteHeaders, throughBff } from "./bff";

const shortSession = process.env.E2E_SHORT_SESSION === "1";
const redis = process.env.BFF_REDIS_CONTAINER ?? "event-sourcing-lab-redis-1";
const cookieName = setting("BFF_SECURE_COOKIES") === "true" ? "__Host-lab_session" : "lab_session";

const test = base.extend<{ user: { email: string; password: string; customerId: string } }>({
  request: async ({ page }, use) => use(throughBff(page.request)),
  user: async ({ page }, use) => {
    const email = `refresh-${crypto.randomUUID().slice(0, 8)}@example.com`;
    const password = `refresh ${crypto.randomUUID()}`;
    const http = throughBff(page.request);
    await http.post("/api/identity/customers", { data: { email, password } });
    await use({ email, password, customerId: "" });
  },
});

test.skip(!shortSession, "needs identity running with AUTH_SESSION_MINUTES=1 (make web-e2e-refresh does that and sets E2E_SHORT_SESSION=1)");
test.setTimeout(240_000);

const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

const stored = (id: string, field: string): string => execFileSync("docker", ["exec", redis, "redis-cli", "HGET", `lab:bff:session:${id}`, field], { encoding: "utf8" }).trim();

const sessionId = async (page: Page): Promise<string> => {
  const cookie = (await page.context().cookies()).find((c) => c.name === cookieName);
  expect(cookie, "the session cookie exists").toBeDefined();
  return cookie!.value;
};

async function signIn(page: Page, user: { email: string; password: string }): Promise<void> {
  await page.addInitScript(() => localStorage.setItem("lab.locale", "pt-BR"));
  await page.goto("/");
  await page.getByLabel("E-mail").fill(user.email);
  await page.getByLabel("Senha").fill(user.password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
}

async function openAccount(request: APIRequestContext, customerId: string): Promise<string> {
  const opened = await request.post("/api/accounts/accounts", { headers: key(), data: { holderId: customerId, currency: "BRL" } });
  return (await opened.json()).accountId as string;
}

const deposit = (request: APIRequestContext, id: string, amount: number) => request.post(`/api/accounts/accounts/${id}/deposits`, { headers: key(), data: { amount } });

test("the access token expires behind the BFF and the console keeps working without the user noticing, streams included", async ({ page, request, user }) => {
  const toBrowser: { url: string; auth: string | undefined; lastEventId: string | undefined; at: number }[] = [];
  page.on("request", (r) => toBrowser.push({ url: r.url(), auth: r.headers().authorization, lastEventId: r.headers()["last-event-id"], at: Date.now() }));
  const logins: { status: number; body: string }[] = [];
  page.on("response", async (r) => {
    if (new URL(r.url()).pathname === "/bff/session" && r.request().method() === "POST") logins.push({ status: r.status(), body: await r.text() });
  });

  await signIn(page, user);
  const signedInAt = Date.now();
  const me = await (await page.request.get("/bff/session", { headers: sameSiteHeaders })).json();
  const id = await openAccount(request, me.customerId);
  const session = await sessionId(page);
  const before = Number(stored(session, "v"));
  await page.goto(`/#/accounts/${id}`);
  await expect(page.locator('.badge[data-live="true"]')).toBeVisible();
  expect(logins[0]?.status).toBe(200);
  expect(logins[0]?.body, "the login body carries no token").not.toMatch(/token|eyJ/i);

  expect((await deposit(request, id, 100)).status()).toBe(200);
  await expect(page.getByTestId("balance")).toContainText("100,00");
  await page.evaluate(() => ((window as unknown as { marker: number }).marker = 7));

  await expect.poll(() => Number(stored(session, "v")), { timeout: 70_000, intervals: [1_000] }).toBeGreaterThan(before);
  expect((Date.now() - signedInAt) / 1000, "the stream that ended at token expiry reconnected into a renewed session").toBeLessThan(70);

  const streams = toBrowser.filter((r) => r.url.endsWith("/stream"));
  await expect.poll(() => toBrowser.filter((r) => r.url.endsWith("/stream") && r.lastEventId).length, { timeout: 40_000 }).toBeGreaterThanOrEqual(1);
  expect(streams[0]?.lastEventId, "the first connection has nothing to resume").toBeUndefined();
  await expect(page.locator('.badge[data-live="true"]')).toBeVisible();

  expect((await deposit(request, id, 50)).status()).toBe(200);
  await expect(page.getByTestId("balance")).toContainText("150,00");

  await page.waitForTimeout(Math.max(0, signedInAt + 105_000 - Date.now()));
  expect((await deposit(request, id, 1)).status(), "the access token of the login is dead by now, yet the session works").toBe(200);
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  expect(Number(stored(session, "v")), "more than one renewal happened").toBeGreaterThanOrEqual(before + 2);

  expect(toBrowser.filter((r) => r.auth !== undefined), "no request from the page ever carried an Authorization header").toEqual([]);
  expect(toBrowser.filter((r) => /\/sessions\/refresh/.test(r.url)), "the browser never calls the refresh route").toEqual([]);
  await page.goto("/#/");
  await page.goto(`/#/accounts/${id}`);
  await expect(page.getByTestId("balance")).toContainText("151,00");
  await expect(page.getByRole("status").filter({ hasText: "Sua sessão expirou" })).toHaveCount(0);
  const storage = await page.evaluate(() => JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }) + document.cookie);
  expect(storage).not.toMatch(/eyJ|refresh/i);

  await page.getByRole("button", { name: /^Menu de / }).click();
  await page.getByRole("menuitem", { name: /^(Sair|Sign out)$/ }).click();
  await expect(page.getByRole("button", { name: "Entrar" })).toBeVisible();
  expect(stored(session, "v"), "logout deleted the session on the server").toBe("");
});

test("when the server side session is gone the console signs out with the expired notice at the next call", async ({ page, user }) => {
  await signIn(page, user);
  const session = await sessionId(page);
  execFileSync("docker", ["exec", redis, "redis-cli", "DEL", `lab:bff:session:${session}`]);

  await page.goto("/#/transfers");
  await page.goto("/#/");

  await expect(page.getByRole("status").filter({ hasText: "Sua sessão expirou" })).toBeVisible({ timeout: 30_000 });
  await expect(page.getByLabel("E-mail")).toBeVisible();
});
