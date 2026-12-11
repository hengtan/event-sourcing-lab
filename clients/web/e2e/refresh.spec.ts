import { expect, test as base, type APIRequestContext, type Page } from "@playwright/test";

const accounts = "http://localhost:5080";
const identity = "http://localhost:5088";

const shortSession = process.env.E2E_SHORT_SESSION === "1";

const test = base.extend<{ user: { email: string; password: string; customerId: string; token: string } }>({
  user: async ({ request }, use) => {
    const email = `refresh-${crypto.randomUUID().slice(0, 8)}@example.com`;
    const password = `refresh ${crypto.randomUUID()}`;
    await request.post(`${identity}/customers`, { data: { email, password } });
    const login = await (await request.post(`${identity}/sessions`, { data: { email, password } })).json();
    await use({ email, password, customerId: login.customerId, token: login.accessToken });
  },
});

test.skip(!shortSession, "needs identity running with AUTH_SESSION_MINUTES=1 (make web-e2e-refresh does that and sets E2E_SHORT_SESSION=1)");
test.setTimeout(240_000);

interface Renewal {
  at: number;
  sent: string;
  received: { accessToken: string; refreshToken: string; expiresInSeconds: number };
}

const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

function watchRenewals(page: Page): Renewal[] {
  const renewals: Renewal[] = [];
  page.on("response", async (response) => {
    if (!response.url().endsWith("/sessions/refresh") || response.status() !== 200) return;
    const sent = JSON.parse(response.request().postData() ?? "{}").refreshToken as string;
    renewals.push({ at: Date.now(), sent, received: await response.json() });
  });
  return renewals;
}

async function signIn(page: Page, user: { email: string; password: string }): Promise<void> {
  await page.addInitScript(() => localStorage.setItem("lab.locale", "pt-BR"));
  await page.goto("/");
  await page.getByLabel("E-mail").fill(user.email);
  await page.getByLabel("Senha").fill(user.password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
}

async function openAccount(request: APIRequestContext, user: { customerId: string; token: string }): Promise<string> {
  const opened = await request.post(`${accounts}/accounts`, { headers: { ...key(), Authorization: `Bearer ${user.token}` }, data: { holderId: user.customerId, currency: "BRL" } });
  return (await opened.json()).accountId as string;
}

const deposit = (request: APIRequestContext, token: string, id: string, amount: number) =>
  request.post(`${accounts}/accounts/${id}/deposits`, { headers: { ...key(), Authorization: `Bearer ${token}` }, data: { amount } });

test("the access token expires and the console keeps working without the user noticing, streams included", async ({ page, request, user }) => {
  const renewals = watchRenewals(page);
  const streams: { at: number; auth: string | undefined; lastEventId: string | undefined }[] = [];
  page.on("request", (r) => {
    if (r.url().endsWith("/stream")) streams.push({ at: Date.now(), auth: r.headers().authorization, lastEventId: r.headers()["last-event-id"] });
  });
  const logins: { expiresInSeconds: number; refreshToken: string }[] = [];
  page.on("response", async (r) => {
    if (r.url().endsWith("/sessions") && r.request().method() === "POST") logins.push(await r.json());
  });
  const id = await openAccount(request, user);
  const signedInAt = Date.now();
  await signIn(page, user);
  await page.goto(`/#/accounts/${id}`);
  await expect(page.locator('.badge[data-live="true"]')).toBeVisible();
  expect(logins[0]?.expiresInSeconds, "this spec needs the one minute access token").toBe(60);

  expect((await deposit(request, user.token, id, 100)).status()).toBe(200);
  await expect(page.getByTestId("balance")).toContainText("100,00");
  await page.evaluate(() => ((window as unknown as { marker: number }).marker = 7));
  const firstStreamToken = streams[0]?.auth;
  expect(firstStreamToken).toMatch(/^Bearer /);

  await expect.poll(() => renewals.length, { timeout: 70_000, intervals: [1_000] }).toBeGreaterThanOrEqual(1);
  const first = renewals[0]!;
  expect(first.sent).toBe(logins[0]?.refreshToken);
  expect(first.received.refreshToken).not.toBe(first.sent);
  expect((first.at - signedInAt) / 1000, "renewed ahead of expiry, not after").toBeLessThan(55);

  await expect.poll(() => streams.some((s) => s.auth === `Bearer ${first.received.accessToken}`), { timeout: 10_000 }).toBe(true);
  const reconnect = streams.find((s) => s.auth === `Bearer ${first.received.accessToken}`)!;
  expect(reconnect.lastEventId, "the reconnect resumes from the last event").toBeTruthy();
  await expect(page.locator('.badge[data-live="true"]')).toBeVisible();

  expect((await deposit(request, user.token, id, 50)).status()).toBe(200);
  await expect(page.getByTestId("balance")).toContainText("150,00");

  await page.waitForTimeout(Math.max(0, signedInAt + 105_000 - Date.now()));
  const stale = await deposit(request, user.token, id, 1);
  expect(stale.status(), "the access token the user logged in with is really dead on the server by now").toBe(401);

  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  expect(renewals.length).toBeGreaterThanOrEqual(2);
  await page.goto("/#/");
  await page.goto(`/#/accounts/${id}`);
  await expect(page.getByTestId("balance")).toContainText("150,00");
  await expect(page.getByRole("status").filter({ hasText: "Sua sessão expirou" })).toHaveCount(0);
  const latest = renewals[renewals.length - 1]!;
  const storage = await page.evaluate(() => JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }) + document.cookie);
  for (const r of renewals) expect(storage).not.toContain(r.received.refreshToken);
  expect(storage).not.toContain(logins[0]!.refreshToken);

  const deleted = page.waitForRequest((r) => r.method() === "DELETE" && r.url().endsWith("/sessions/current"));
  await page.getByRole("button", { name: /^Menu de / }).click();
  await page.getByRole("menuitem", { name: /^(Sair|Sign out)$/ }).click();
  expect(JSON.parse((await deleted).postData() ?? "{}").refreshToken, "logout sends the current refresh token").toBe(latest.received.refreshToken);
  await expect(page.getByRole("button", { name: "Entrar" })).toBeVisible();
  const replay = await request.post(`${identity}/sessions/refresh`, { data: { refreshToken: latest.received.refreshToken } });
  expect(replay.status(), "logout revoked the refresh family").toBe(401);
});

test("a stolen and replayed refresh token revokes the family and the console signs out at its next renewal", async ({ page, request, user }) => {
  const renewals = watchRenewals(page);
  await signIn(page, user);
  await expect.poll(() => renewals.length, { timeout: 70_000, intervals: [1_000] }).toBeGreaterThanOrEqual(1);
  const spent = renewals[0]!.sent;

  const replay = await request.post(`${identity}/sessions/refresh`, { data: { refreshToken: spent } });
  expect(replay.status()).toBe(401);

  await expect(page.getByRole("status").filter({ hasText: "Sua sessão expirou" })).toBeVisible({ timeout: 75_000 });
  await expect(page.getByLabel("E-mail")).toBeVisible();
});
