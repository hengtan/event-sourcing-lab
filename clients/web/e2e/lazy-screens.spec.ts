import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page, type Request } from "@playwright/test";

const module = (name: string) => new RegExp(`/${name}(\\.tsx|-[\\w-]+\\.js)(\\?|$)`);
const WORKSHOP = module("WorkshopScreen");
const STOCK = module("StockScreen");

async function fakeSession(page: Page, answer: () => Promise<void> = async () => undefined): Promise<void> {
  await page.addInitScript(() => localStorage.setItem("lab.locale", "pt-BR"));
  await page.route("**/bff/session", async (route) => {
    if (route.request().method() !== "GET") return route.fulfill({ status: 204 });
    await answer();
    await route.fulfill({
      json: { customerId: "00000000-0000-4000-8000-000000000001", tenantId: "uk", email: "ana@example.com", roles: ["operator"], expiresAt: new Date(Date.now() + 3_600_000).toISOString() },
    });
  });
  await page.route("**/api/**", (route) => route.fulfill({ status: 503, contentType: "application/problem+json", body: JSON.stringify({ title: "service.unavailable", status: 503 }) }));
}

test("the route's screen is fetched at boot alongside the session check, and another screen only once its menu link is reached", async ({ page }) => {
  const problems: string[] = [];
  page.on("pageerror", (e) => problems.push(e.message));
  const seen: string[] = [];
  let workshopAsked!: () => void;
  const workshop = new Promise<boolean>((resolve) => (workshopAsked = () => resolve(true)));
  page.on("request", (r: Request) => {
    seen.push(new URL(r.url()).pathname);
    if (WORKSHOP.test(r.url())) workshopAsked();
  });
  let workshopBeforeSession = false;
  await fakeSession(page, async () => {
    workshopBeforeSession = await Promise.race([workshop, new Promise<boolean>((resolve) => setTimeout(() => resolve(false), 10_000))]);
  });

  await page.goto("/#/workshop");

  await expect(page.getByRole("heading", { level: 1, name: "A leitura é reconstruível?" })).toBeVisible();
  expect(workshopBeforeSession, "the workshop code was requested while the session check was still open").toBe(true);
  expect(seen.filter((p) => STOCK.test(p)), "the stock screen is not fetched before anyone asks for it").toEqual([]);

  const nav = page.getByRole("navigation", { name: "Principal" });
  const stockCode = page.waitForRequest(STOCK);
  await nav.getByRole("link", { name: "Estoque" }).hover();
  await stockCode;
  await nav.getByRole("link", { name: "Estoque" }).click();

  const heading = page.getByRole("heading", { level: 1, name: "Quanto há de cada item" });
  await expect(heading).toBeVisible();
  await expect(heading).toBeFocused();
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
  expect(problems).toEqual([]);
});

test("a screen whose code cannot be fetched keeps its title, says so, and a reload brings it back", async ({ page }) => {
  const problems: string[] = [];
  page.on("pageerror", (e) => problems.push(e.message));
  await fakeSession(page);
  await page.route(WORKSHOP, (route) => route.abort("failed"));

  await page.goto("/#/");
  await page.getByRole("navigation", { name: "Principal" }).getByRole("link", { name: "Oficina" }).click();

  await expect(page.getByRole("alert")).toContainText("Esta tela não carregou");
  await expect(page.getByRole("heading", { level: 1, name: "Oficina" })).toBeVisible();
  await expect(page.getByRole("navigation", { name: "Principal" })).toBeVisible();
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);

  await page.unroute(WORKSHOP);
  await page.getByRole("button", { name: "Recarregar a página" }).click();

  await expect(page.getByRole("heading", { level: 1, name: "A leitura é reconstruível?" })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveCount(0);
  expect(problems).toEqual([]);
});
