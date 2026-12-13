import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { registerAndSignIn, throughBff } from "./bff";

const day = 86_400_000;

async function openWithHistory(page: Page, rows: { ago: number; amount: number; kind: string; merchant?: string }[], locale = "en") {
  const user = await registerAndSignIn(page, "chart", locale === "pt" ? "pt-BR" : "en");
  const opened = await throughBff(page.request).post("/api/accounts/accounts", { headers: { "Idempotency-Key": crypto.randomUUID() }, data: { holderId: user.customerId, currency: "BRL" } });
  const id = (await opened.json()).accountId as string;
  const now = Date.now();
  const lines: { id: string; kind: string; eventType: string; amount: number; at: string; reference: null; merchant: string | null }[] = [{ id: `${id}:0`, kind: "account-opened", eventType: "AccountOpened", amount: 0, at: new Date(now - (rows[0]!.ago + 0.2) * day).toISOString(), reference: null, merchant: null }];
  rows.forEach((r, i) => lines.push({ id: `${id}:${i + 1}`, kind: r.kind, eventType: r.kind, amount: r.amount, at: new Date(now - r.ago * day).toISOString(), reference: null, merchant: r.merchant ?? null }));
  const balance = Math.round(lines.reduce((s, l) => s + l.amount, 0) * 100) / 100;
  await page.route(new RegExp(`/accounts/${id}/ledger`), (route) => route.fulfill({ json: { accountId: id, balance, version: lines.length - 1, currency: "BRL", holderId: user.customerId } }));
  await page.route(new RegExp(`/accounts/${id}/statement`), (route) => route.fulfill({ json: { accountId: id, balance, lines } }));
  await page.goto(`/#/accounts/${id}`);
  await page.reload();
  await page.getByRole("button", { name: locale === "pt" ? "Razão" : "Ledger", exact: true }).click();
  await expect(page.getByTestId("balance-chart")).toBeVisible();
}

const history = [
  { ago: 18, amount: 2500, kind: "deposit" },
  { ago: 15, amount: -64.9, kind: "card-purchase", merchant: "Corner Coffee" },
  { ago: 11, amount: -820, kind: "withdrawal" },
  { ago: 6, amount: 1800, kind: "deposit" },
  { ago: 2, amount: -212.4, kind: "card-purchase", merchant: "Market Hall" },
];

async function violations(page: Page): Promise<string[]> {
  await page.waitForTimeout(700);
  const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  return result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`);
}

for (const scheme of ["light", "dark"] as const) {
  test(`the balance chart, summary and symbol pass axe in ${scheme}`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme });
    await openWithHistory(page, history);
    await expect(page.getByTestId("chart-summary")).toContainText("Largest money in");
    await expect(page.getByTestId("chart-summary")).toContainText("Movements5");
    expect(await violations(page)).toEqual([]);
    await page.getByTestId("balance-chart").hover({ position: { x: 300, y: 80 } });
    await expect(page.locator(".chart-tip")).toBeVisible();
    expect(await violations(page)).toEqual([]);
  });
}

test("a short history says where it starts, steps instead of padding empty days, and works from the keyboard", async ({ page }) => {
  await openWithHistory(page, history);
  await expect(page.getByText(/^History starts on /)).toBeVisible();
  const chart = page.getByTestId("balance-chart");
  await chart.focus();
  await expect(page.locator(".chart-tip")).toContainText("Market Hall");
  await page.keyboard.press("ArrowLeft");
  await expect(page.locator(".chart-tip")).toContainText("Deposit");
  await page.keyboard.press("End");
  await expect(page.locator(".chart-tip")).toContainText("Market Hall");
});

test("the currency symbol is raised, small and spaced from the digits in the balance", async ({ page }) => {
  await openWithHistory(page, history, "pt");
  const symbol = page.getByTestId("balance").locator(".cu");
  const digits = page.getByTestId("balance");
  const [s, d] = await Promise.all([symbol.boundingBox(), digits.boundingBox()]);
  expect(s!.height).toBeLessThan(d!.height / 1.5);
  const fontSizes = await page.evaluate(() => {
    const el = document.querySelector("[data-testid=balance]")!;
    return { whole: parseFloat(getComputedStyle(el).fontSize), symbol: parseFloat(getComputedStyle(el.querySelector(".cu")!).fontSize) };
  });
  expect(fontSizes.symbol).toBeLessThan(fontSizes.whole * 0.6);
  const gap = await page.evaluate(() => {
    const cu = document.querySelector("[data-testid=balance] .cu")!;
    const glyphs = document.createRange();
    glyphs.setStart(cu.firstChild!, 0);
    glyphs.setEnd(cu.firstChild!, 2);
    const digits = document.createRange();
    digits.selectNodeContents(cu.nextSibling!);
    return digits.getBoundingClientRect().left - glyphs.getBoundingClientRect().right;
  });
  expect(gap).toBeGreaterThanOrEqual(3);
});

test("no horizontal overflow on a phone", async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 800 });
  await openWithHistory(page, history);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
});

test("a stale account link shows a proper not-found page with a way back", async ({ page }) => {
  await registerAndSignIn(page, "gone", "en");
  await page.goto(`/#/accounts/${crypto.randomUUID()}`);
  await page.reload();
  await expect(page.getByTestId("account-not-found")).toBeVisible();
  await expect(page.getByRole("heading", { level: 1, name: "Account not found" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Your balance" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Try again" })).toHaveCount(0);
  expect(await violations(page)).toEqual([]);
  await page.getByRole("button", { name: "Back to accounts" }).click();
  await expect(page).toHaveURL(/#\/$/);
});
