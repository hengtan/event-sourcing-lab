import AxeBuilder from "@axe-core/playwright";
import { expect, test as base, type APIRequestContext } from "@playwright/test";

const accounts = "http://localhost:5080";
const identity = "http://localhost:5088";

const current = { token: "", customerId: "" };

const test = base.extend<{ user: void }>({
  user: [
    async ({ page, request }, use) => {
      const email = `e2e-${crypto.randomUUID().slice(0, 8)}@example.com`;
      const password = `e2e ${crypto.randomUUID()}`;
      await request.post(`${identity}/customers`, { data: { email, password } });
      const login = await (await request.post(`${identity}/sessions`, { data: { email, password } })).json();
      Object.assign(current, { token: login.accessToken, customerId: login.customerId });
      const session = { token: login.accessToken, customerId: login.customerId, email, expiresAt: Date.now() + 25 * 60_000 };
      await page.addInitScript((value) => {
        if (!sessionStorage.getItem("lab.session")) sessionStorage.setItem("lab.session", JSON.stringify(value));
        if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", "pt-BR");
      }, session);
      await use();
    },
    { auto: true },
  ],
});

async function openAccount(request: APIRequestContext): Promise<string> {
  const opened = await request.post(`${accounts}/accounts`, {
    headers: { "Idempotency-Key": crypto.randomUUID(), Authorization: `Bearer ${current.token}` },
    data: { holderId: current.customerId, currency: "BRL" },
  });
  return (await opened.json()).accountId as string;
}

for (const [status, title, portuguese] of [
  [429, "rate_limited", "Você está indo rápido demais. Nada foi perdido. Tente de novo em 7 s."],
  [503, "service_saturated", "O serviço está ocupado agora e nada foi alterado. Tente de novo em 7 s."],
] as const) {
  test(`a ${status} on a deposit shows one calm message with the wait, retries with the same key, and passes axe`, async ({ page, request }) => {
    const id = await openAccount(request);
    const keys: string[] = [];
    await page.route("**/accounts/*/deposits", async (route) => {
      keys.push(route.request().headers()["idempotency-key"] ?? "");
      if (keys.length === 1) {
        await route.fulfill({
          status,
          headers: { "Retry-After": "7", "Content-Type": "application/problem+json" },
          body: JSON.stringify({ title, status, detail: "internal detail", retryAfterSeconds: 7 }),
        });
      } else {
        await route.continue();
      }
    });
    await page.goto(`/#/accounts/${id}`);
    await expect(page.getByTestId("balance")).toContainText("0,00");

    await page.getByLabel("Valor").fill("25,00");
    await page.getByRole("button", { name: "Confirmar" }).click();
    await expect(page.getByRole("alert")).toHaveCount(1);
    await expect(page.getByRole("alert")).toHaveText(portuguese);
    await expect(page.getByRole("alert")).not.toContainText("internal detail");
    await expect(page.getByTestId("balance")).toContainText("0,00");
    const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(result.violations.map((v) => v.id)).toEqual([]);

    await page.getByRole("button", { name: "Confirmar" }).click();
    await expect(page.getByTestId("balance")).toContainText("25,00");
    expect(keys.length).toBe(2);
    expect(keys[1]).toBe(keys[0]);
  });
}

test("the same message appears in English", async ({ page, request }) => {
  await page.addInitScript(() => localStorage.setItem("lab.locale", "en"));
  const id = await openAccount(request);
  await page.route("**/accounts/*/deposits", (route) =>
    route.fulfill({ status: 429, headers: { "Retry-After": "7", "Content-Type": "application/problem+json" }, body: JSON.stringify({ title: "rate_limited", status: 429, retryAfterSeconds: 7 }) }),
  );
  await page.goto(`/#/accounts/${id}`);
  await page.getByLabel("Amount").fill("25.00");
  await page.getByRole("button", { name: "Confirm" }).click();
  await expect(page.getByRole("alert")).toHaveText("You are going a little fast. Nothing was lost. Try again in 7 s.");
});
