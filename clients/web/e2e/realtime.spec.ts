import AxeBuilder from "@axe-core/playwright";
import { registerAndSignIn, throughBff } from "./bff";
import { expect, test as base, type APIRequestContext, type Page, type Request } from "@playwright/test";

const current = { customerId: "", email: "" };
const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

const test = base.extend<{ user: void; csp: string[] }>({
  request: async ({ page }, use) => use(throughBff(page.request)),
  user: [
    async ({ page }, use) => {
      const user = await registerAndSignIn(page, "rt");
      Object.assign(current, { customerId: user.customerId, email: user.email });
      await use();
    },
    { auto: true },
  ],
  csp: [
    async ({ page }, use) => {
      const problems: string[] = [];
      page.on("console", (m) => {
        if (/content security policy/i.test(m.text())) problems.push(m.text());
      });
      page.on("pageerror", (e) => problems.push(`erro na página: ${e.message}`));
      await use(problems);
      expect(problems).toEqual([]);
    },
    { auto: true },
  ],
});

async function openAccount(request: APIRequestContext, funded = 0): Promise<string> {
  const opened = await request.post(`/api/accounts/accounts`, { headers: { ...key() }, data: { holderId: current.customerId, currency: "BRL" } });
  const id = (await opened.json()).accountId as string;
  if (funded) await request.post(`/api/accounts/accounts/${id}/deposits`, { headers: { ...key() }, data: { amount: funded } });
  return id;
}

const deposit = (request: APIRequestContext, id: string, amount: number) =>
  request.post(`/api/accounts/accounts/${id}/deposits`, { headers: { ...key() }, data: { amount } });

const streamPath = (url: URL) => /\/(accounts|transfers)\/[^/]+\/stream$/.test(url.pathname);
const isStream = (r: Request) => streamPath(new URL(r.url()));

async function noViolations(page: Page, label: string) {
  await page.evaluate(() => Promise.allSettled(document.getAnimations().filter((a) => a.effect?.getComputedTiming().iterations !== Infinity).map((a) => a.finished)));
  const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`), label).toEqual([]);
}

test("a deposit made through the API appears in the open console without a reload, over the stream, with the cookie and no token in a header", async ({ page, request }) => {
  const id = await openAccount(request);
  const streamRequest = page.waitForRequest(isStream);
  const ledgerReads: string[] = [];
  page.on("request", (r) => {
    if (r.url().includes(`/accounts/${id}/ledger`)) ledgerReads.push(r.url());
  });

  await page.goto(`/#/accounts/${id}`);
  await page.evaluate(() => ((window as unknown as { marker: number }).marker = 42));
  await expect(page.getByTestId("balance")).toContainText("0,00");
  const live = page.locator('.badge[data-live="true"]');
  await expect(live).toBeVisible();
  await expect(live).toContainText("ao vivo");

  const opened = await streamRequest;
  expect(opened.headers().authorization, "the browser sends no token").toBeUndefined();
  expect(new URL(opened.url()).origin, "the stream goes through the same origin").toBe("http://localhost:5173");
  expect(new URL(opened.url()).pathname).toMatch(/^\/api\/accounts\/accounts\/[^/]+\/stream$/);
  expect(new URL(opened.url()).search).toBe("");

  const quiet = ledgerReads.length;
  await page.waitForTimeout(3_000);
  expect(ledgerReads.length, "no polling while the stream is live").toBe(quiet);

  const before = await page.getByTestId("balance").boundingBox();
  expect((await deposit(request, id, 150)).status()).toBe(200);
  await expect(page.getByTestId("balance")).toContainText("150,00");
  await expect(page.getByText("Depósito", { exact: true })).toBeVisible();
  expect(ledgerReads.length - quiet, "one refresh per pushed change, not a polling storm").toBeLessThanOrEqual(3);

  expect((await deposit(request, id, 50)).status()).toBe(200);
  await expect(page.getByTestId("balance")).toContainText("200,00");
  expect(await page.evaluate(() => (window as unknown as { marker: number }).marker), "the page was never reloaded").toBe(42);
  const after = await page.getByTestId("balance").boundingBox();
  expect(after?.y, "the balance did not move down the page").toBe(before?.y);
  expect(after?.height, "the balance did not change height").toBe(before?.height);
});

test("a transfer receipt follows the saga over its own stream until it completes", async ({ page, request }) => {
  const from = await openAccount(request, 100);
  const to = await openAccount(request);
  const started = await request.post(`/api/transfers/transfers`, {
    headers: { "Idempotency-Key": crypto.randomUUID() },
    data: { fromAccountId: from, toAccountId: to, amount: 30 },
  });
  expect(started.status()).toBe(202);
  const { transferId } = (await started.json()) as { transferId: string };
  const streamRequest = page.waitForRequest((r) => isStream(r) && r.url().includes(`/transfers/${transferId}/`));

  await page.goto(`/#/transfers/${transferId}`);

  expect((await streamRequest).headers().authorization).toBeUndefined();
  await expect(page.getByRole("heading", { name: "Transferência concluída" })).toBeVisible();
  await expect(page.getByRole("list", { name: "Etapas da transferência" }).getByText("Feito")).toHaveCount(3);
});

test("when streaming is refused the console keeps working and falls back to reading on a timer", async ({ page, request }) => {
  await page.route(streamPath, (route) => route.fulfill({ status: 429, contentType: "application/problem+json", body: JSON.stringify({ title: "stream.too_many", status: 429 }) }));
  const id = await openAccount(request);

  await page.goto(`/#/accounts/${id}`);
  await expect(page.getByTestId("balance")).toContainText("0,00");
  await expect(page.locator('.badge[data-live="true"]')).toHaveCount(0);

  await deposit(request, id, 75);
  await expect(page.getByTestId("balance")).toContainText("75,00", { timeout: 25_000 });
});

for (const scheme of ["light", "dark"] as const) {
  test(`the live account and receipt pass the WCAG AA checks in the ${scheme} theme`, async ({ page, request }) => {
    await page.emulateMedia({ colorScheme: scheme });
    const from = await openAccount(request, 80);
    const to = await openAccount(request);
    const started = await request.post(`/api/transfers/transfers`, { headers: { "Idempotency-Key": crypto.randomUUID() }, data: { fromAccountId: from, toAccountId: to, amount: 10 } });
    const { transferId } = (await started.json()) as { transferId: string };

    await page.goto(`/#/accounts/${from}`);
    await expect(page.locator('.badge[data-live="true"]')).toBeVisible();
    await noViolations(page, `conta ao vivo (${scheme})`);

    await page.goto(`/#/transfers/${transferId}`);
    await expect(page.getByRole("heading", { name: "Transferência concluída" })).toBeVisible();
    await noViolations(page, `recibo (${scheme})`);
  });
}
