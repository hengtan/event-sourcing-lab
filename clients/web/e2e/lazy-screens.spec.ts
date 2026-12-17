import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page, type Request } from "@playwright/test";
import { readFileSync } from "node:fs";
import { join } from "node:path";

const module = (name: string) => new RegExp(`/${name}(\\.tsx|-[\\w-]+\\.js)(\\?|$)`);
const WORKSHOP = module("WorkshopScreen");
const STOCK = module("StockScreen");
const SCREENS = ["AccountPicker", "AccountScreen", "AnalyticsScreen", "OperationsScreen", "OrderForm", "OrderRun", "PrivacyScreen", "SecurityScreen", "StockScreen", "TransferForm", "TransferRun", "WorkshopScreen"];
const ACCOUNT = "6f1c2b3a-0d4e-4f5a-8b6c-7d8e9f0a1b2c";

interface BundleReport {
  initialJs: { files: string[] };
  screens: { source: string; files: string[] }[];
}

const report: BundleReport | undefined = process.env.E2E_PREVIEW ? JSON.parse(readFileSync(join(process.env.E2E_PREVIEW, "report.json"), "utf8")) : undefined;

function scriptsOf(page: Page): string[] {
  const seen: string[] = [];
  page.on("request", (r: Request) => {
    const path = new URL(r.url()).pathname;
    if (/\.(m?js|tsx?)$/.test(path)) seen.push(path);
  });
  return seen;
}

const screensIn = (paths: string[]) => SCREENS.filter((name) => paths.some((p) => module(name).test(p)));
const built = (paths: string[]) => [...new Set(paths.filter((p) => p.startsWith("/assets/")).map((p) => p.slice(1)))].sort();

function problemsOf(page: Page): string[] {
  const problems: string[] = [];
  page.on("pageerror", (e) => problems.push(e.message));
  page.on("console", (m) => {
    if (m.type() === "error" && /Content Security Policy/i.test(m.text())) problems.push(m.text());
  });
  return problems;
}

async function watchPending(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const flag = window as unknown as { screenPendingSeen?: boolean };
    new MutationObserver(() => {
      if (document.querySelector(".screen-pending")) flag.screenPendingSeen = true;
    }).observe(document, { childList: true, subtree: true });
  });
}

const pendingSeen = (page: Page) => page.evaluate(() => (window as unknown as { screenPendingSeen?: boolean }).screenPendingSeen === true);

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

async function noSession(page: Page): Promise<void> {
  await page.addInitScript(() => localStorage.setItem("lab.locale", "pt-BR"));
  await page.route("**/bff/session", (route) => route.fulfill({ status: 401, contentType: "application/problem+json", body: JSON.stringify({ title: "session.required", status: 401 }) }));
  await page.route("**/api/**", (route) => route.fulfill({ status: 503, contentType: "application/problem+json", body: JSON.stringify({ title: "service.unavailable", status: 503 }) }));
}

for (const [where, path] of [["the home page", "/#/"], ["an account link", `/#/accounts/${ACCOUNT}`]] as const) {
  test(`a visitor without a session who opens ${where} gets the sign-in page and none of the code behind it`, async ({ page }) => {
    const problems = problemsOf(page);
    const scripts = scriptsOf(page);
    await noSession(page);

    await page.goto(path);

    await expect(page.getByRole("heading", { level: 1, name: "Entrar" })).toBeVisible();
    await page.waitForLoadState("networkidle");
    expect(screensIn(scripts), "no screen behind sign-in is fetched").toEqual([]);
    if (report) expect(built(scripts), "exactly the initial JS of the bundle report").toEqual([...report.initialJs.files].sort());
    expect(problems).toEqual([]);
  });
}

for (const signed of [false, true]) {
  test(`the e-mail confirmation link fetches no screen behind sign-in, for a visitor ${signed ? "with" : "without"} a session`, async ({ page }) => {
    const problems = problemsOf(page);
    const scripts = scriptsOf(page);
    let answered!: () => void;
    const session = new Promise<void>((resolve) => (answered = resolve));
    if (signed) await fakeSession(page, async () => answered());
    else {
      await noSession(page);
      answered();
    }

    await page.goto("/#/confirm-email?token=abc");

    await expect(page.getByRole("heading", { level: 1, name: "Este link não funcionou" })).toBeVisible();
    await session;
    await page.waitForLoadState("networkidle");
    expect(screensIn(scripts)).toEqual([]);
    if (report) expect(built(scripts)).toEqual([...report.initialJs.files].sort());
    expect(problems).toEqual([]);
  });
}

test("a signed-in visitor who lands on the accounts list downloads the initial JS and what that screen adds, and no other screen", async ({ page }) => {
  const problems = problemsOf(page);
  const scripts = scriptsOf(page);
  await fakeSession(page);

  await page.goto("/#/");

  await expect(page.getByRole("heading", { level: 1, name: "Suas contas" })).toBeVisible();
  await page.waitForLoadState("networkidle");
  expect(screensIn(scripts)).toEqual(["AccountPicker"]);
  const picker = report?.screens.find((s) => s.source === "src/features/account/AccountPicker.tsx");
  if (report) expect(built(scripts), "the initial JS plus what the accounts list adds, as the bundle report counts them").toEqual([...new Set([...report.initialJs.files, ...picker!.files])].sort());
  expect(problems).toEqual([]);
});

test("the route's screen is fetched once the session check confirms a session and shows with no loading state, and another screen only once its menu link is reached", async ({ page }) => {
  const problems = problemsOf(page);
  const seen: string[] = [];
  const order: string[] = [];
  page.on("request", (r: Request) => {
    seen.push(new URL(r.url()).pathname);
    if (WORKSHOP.test(r.url())) order.push("workshop code");
  });
  await watchPending(page);
  await fakeSession(page, async () => {
    order.push("session answered");
  });

  await page.goto("/#/workshop");

  await expect(page.getByRole("heading", { level: 1, name: "A leitura é reconstruível?" })).toBeVisible();
  expect(order, "the workshop code is requested only after the BFF said who is signed in").toEqual(["session answered", "workshop code"]);
  expect(await pendingSeen(page), "the first screen never showed its loading state").toBe(false);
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

test("a screen whose code failed to arrive while the pointer passed over its menu link opens once the connection is back", async ({ page }) => {
  const problems = problemsOf(page);
  await fakeSession(page);
  await page.goto("/#/workshop");
  await expect(page.getByRole("heading", { level: 1, name: "A leitura é reconstruível?" })).toBeVisible();

  const nav = page.getByRole("navigation", { name: "Principal" });
  let dropped = 0;
  await page.route(STOCK, (route) => {
    dropped++;
    return route.abort("internetdisconnected");
  }, { times: 1 });
  const failed = page.waitForEvent("requestfailed", (r) => STOCK.test(r.url()));
  await nav.getByRole("link", { name: "Estoque" }).hover();
  await failed;
  expect(dropped).toBe(1);

  await nav.getByRole("link", { name: "Estoque" }).click();

  const heading = page.getByRole("heading", { level: 1, name: "Quanto há de cada item" });
  await expect(heading).toBeVisible();
  await expect(heading).toBeFocused();
  await expect(page.getByText("Esta tela não carregou")).toHaveCount(0);
  expect(problems).toEqual([]);
});

test("a screen whose code cannot be fetched keeps its title, says so, takes the focus, and a reload brings it back", async ({ page }) => {
  const problems = problemsOf(page);
  await fakeSession(page);
  await page.route(WORKSHOP, (route) => route.abort("failed"));

  await page.goto("/#/");
  await page.getByRole("navigation", { name: "Principal" }).getByRole("link", { name: "Oficina" }).click();

  await expect(page.getByRole("alert")).toContainText("Esta tela não carregou");
  const title = page.getByRole("heading", { level: 1, name: "Oficina" });
  await expect(title).toBeVisible();
  await expect(title).toBeFocused();
  await expect(page.getByRole("navigation", { name: "Principal" })).toBeVisible();
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);

  await page.unroute(WORKSHOP);
  await page.getByRole("button", { name: "Recarregar a página" }).click();

  await expect(page.getByRole("heading", { level: 1, name: "A leitura é reconstruível?" })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveCount(0);
  expect(problems).toEqual([]);
});
