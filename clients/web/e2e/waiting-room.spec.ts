import AxeBuilder from "@axe-core/playwright";
import { expect, test as base, type APIRequestContext, type Page, type Route } from "@playwright/test";
import { registerAndSignIn, throughBff } from "./bff";

const current = { customerId: "" };

const test = base.extend<{ user: void }>({
  request: async ({ page }, use) => use(throughBff(page.request)),
  user: [
    async ({ page }, use) => {
      current.customerId = (await registerAndSignIn(page)).customerId;
      await use();
    },
    { auto: true },
  ],
});

const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

async function openAccount(request: APIRequestContext, funded = 0): Promise<string> {
  const opened = await request.post("/api/accounts/accounts", { headers: key(), data: { holderId: current.customerId, currency: "BRL" } });
  const id = (await opened.json()).accountId as string;
  if (funded) await request.post(`/api/accounts/accounts/${id}/deposits`, { headers: key(), data: { amount: funded } });
  return id;
}

async function pickAccount(page: Page, label: string, option: RegExp) {
  await page.getByRole("combobox", { name: label }).click();
  await page.getByRole("option", { name: option }).click();
}

const json = (route: Route, status: number, body: unknown, headers: Record<string, string> = {}) =>
  route.fulfill({ status, headers: { "Content-Type": status >= 400 ? "application/problem+json" : "application/json", ...headers }, body: JSON.stringify(body) });

const queued = { title: "transfer_queued", status: 503, retryAfterSeconds: 1, queueToken: "e2e.queue-token", position: 4, queued: 9, estimatedWaitSeconds: 8 };
const ticket = (state: string, position: number) => ({ state, position, queued: 9, estimatedWaitSeconds: position * 2, pollAfterSeconds: 1, expiresAt: "2030-01-01T00:00:00Z", submitBefore: null });

async function reviewTransfer(page: Page, from: string, to: string) {
  await page.goto("/#/transfers");
  await pickAccount(page, "Conta de origem", new RegExp(from.slice(-4)));
  await pickAccount(page, "Conta de destino", new RegExp(to.slice(-4)));
  await page.getByLabel("Valor").fill("40,00");
  await page.getByRole("button", { name: "Revisar transferência" }).click();
  await page.getByRole("button", { name: "Confirmar transferência" }).click();
}

test("a queued transfer shows its place in line, passes axe, and goes out once with the same key when released", async ({ page, request }) => {
  const from = await openAccount(request, 100);
  const to = await openAccount(request);
  const posts: Record<string, string>[] = [];
  const polls: string[] = [];
  let reads = 0;
  await page.route("**/api/transfers/transfers", async (route) => {
    if (route.request().method() !== "POST") return route.continue();
    const headers = route.request().headers();
    posts.push(headers);
    if (posts.length === 1) return json(route, 503, queued, { "Retry-After": "1" });
    return route.continue({ headers: Object.fromEntries(Object.entries(headers).filter(([name]) => name !== "queue-token")) });
  });
  await page.route("**/api/transfers/transfers/waiting-room", async (route) => {
    polls.push(route.request().headers()["queue-token"] ?? "");
    reads++;
    return json(route, 200, reads < 3 ? ticket("waiting", reads === 1 ? 4 : 1) : ticket("released", 0));
  });

  await reviewTransfer(page, from, to);

  const live = page.getByTestId("queue-position");
  await expect(live).toHaveAttribute("aria-live", "polite");
  await expect(live).toContainText("Posição 4 de 9.");
  await expect(page.getByRole("button", { name: "Confirmar transferência" })).toBeDisabled();
  const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(result.violations.map((v) => v.id)).toEqual([]);

  await expect(page.getByRole("heading", { name: "Transferência concluída" })).toBeVisible();
  expect(posts).toHaveLength(2);
  expect(posts[0]!["queue-token"]).toBeUndefined();
  expect(posts[1]!["queue-token"]).toBe("e2e.queue-token");
  expect(posts[1]!["idempotency-key"]).toBe(posts[0]!["idempotency-key"]);
  expect(polls.every((token) => token === "e2e.queue-token")).toBe(true);
  const ledger = await (await request.get(`/api/accounts/accounts/${from}/ledger`)).json();
  expect(ledger.balance).toBe(60);
});

test("leaving the line stops the polling and sends nothing", async ({ page, request }) => {
  const from = await openAccount(request, 100);
  const to = await openAccount(request);
  let posts = 0;
  let polls = 0;
  await page.route("**/api/transfers/transfers", async (route) => {
    if (route.request().method() !== "POST") return route.continue();
    posts++;
    return json(route, 503, queued, { "Retry-After": "1" });
  });
  await page.route("**/api/transfers/transfers/waiting-room", async (route) => {
    polls++;
    return json(route, 200, ticket("waiting", 3));
  });

  await reviewTransfer(page, from, to);
  await expect(page.getByTestId("transfer-queue")).toBeVisible();
  await page.getByRole("button", { name: "Sair da fila" }).click();

  await expect(page.getByText("Você saiu da fila. Nada foi enviado.")).toBeVisible();
  await expect(page.getByTestId("transfer-queue")).toHaveCount(0);
  const seen = polls;
  await page.waitForTimeout(2500);
  expect(polls).toBe(seen);
  expect(posts).toBe(1);
  const ledger = await (await request.get(`/api/accounts/accounts/${from}/ledger`)).json();
  expect(ledger.balance).toBe(100);
});

test("the waiting state reads in English", async ({ page, request }) => {
  await page.addInitScript(() => localStorage.setItem("lab.locale", "en"));
  const from = await openAccount(request, 100);
  const to = await openAccount(request);
  await page.route("**/api/transfers/transfers", (route) => (route.request().method() === "POST" ? json(route, 503, queued, { "Retry-After": "1" }) : route.continue()));
  await page.route("**/api/transfers/transfers/waiting-room", (route) => json(route, 200, ticket("waiting", 4)));

  await page.goto("/#/transfers");
  await pickAccount(page, "Source account", new RegExp(from.slice(-4)));
  await pickAccount(page, "Destination account", new RegExp(to.slice(-4)));
  await page.getByLabel("Amount").fill("40.00");
  await page.getByRole("button", { name: "Review transfer" }).click();
  await page.getByRole("button", { name: "Confirm transfer" }).click();

  await expect(page.getByTestId("queue-position")).toContainText("Position 4 of 9. Estimated wait: 8 s.");
  await expect(page.getByRole("button", { name: "Leave the line" })).toBeVisible();
});
