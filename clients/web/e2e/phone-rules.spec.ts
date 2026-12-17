import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { CURRENT, SAVINGS, account, currentMovements, savingsMovements, stubConsole, type StubOptions } from "./stubbed";

const phones = [["390", { width: 390, height: 844 }], ["360", { width: 360, height: 760 }]] as const;
const desktop = { width: 1440, height: 900 };
const accounts = [account(CURRENT, currentMovements), account(SAVINGS, savingsMovements)];

const types = ["deposit", "withdrawal", "card", "transfer-in", "transfer-out", "transfer-reversal"];
const movement = (type: string, total: number, prior: number | null) => ({
  type, count: 3, totalMinor: String(total), priorCount: prior === null ? null : 2, priorTotalMinor: prior === null ? null : String(prior),
  countDelta: null, totalDeltaMinor: null, totalChangeBasisPoints: null,
});
const week = (id: string, start: string, total: number, prior: number | null) => ({
  week: id, start, priorWeek: prior === null ? null : id.replace("2026", "2025"),
  movements: types.map((t) => (t === "deposit" ? movement(t, total, prior) : movement(t, 0, prior === null ? null : 0))),
});
const series = {
  tenantId: "br", currency: "BRL", timeZone: "America/Sao_Paulo", exponent: 2, from: "2026-W47", to: "2026-W50", lastMovementAt: "2026-12-09T11:00:00Z", types,
  weeks: [week("2026-W47", "2026-11-16", 2_345_678, 2_100_000), week("2026-W48", "2026-11-23", 345_600, null), week("2026-W49", "2026-11-30", 11_223_344, 9_988_776), week("2026-W50", "2026-12-07", 456_700, 456_700)],
  totals: [movement("deposit", 14_371_322, 12_545_476)],
};
const opsItems = [
  { id: "a1", kind: "Divergence", subject: `bank-line:2026-12-08:BRL:${CURRENT}`, detail: "150.00 against 149.99", openedAt: "2026-12-09T08:00:00Z", dueAt: "2026-12-09T16:00:00Z", owner: null, status: "Open", overdue: false, history: [{ at: "2026-12-09T08:00:00Z", actor: "system", action: "Opened" }] },
  { id: "a2", kind: "Divergence", subject: `bank-line:2026-12-07:BRL:${SAVINGS}`, detail: "Missing in the book", openedAt: "2026-12-08T08:00:00Z", dueAt: "2026-12-09T08:00:00Z", owner: "ops@example.com", status: "InProgress", overdue: true, history: [{ at: "2026-12-08T08:00:00Z", actor: "system", action: "Opened" }] },
];

async function open(page: Page, url: string, options: StubOptions) {
  await page.clock.setFixedTime(new Date("2026-12-09T12:00:00Z"));
  const stubbed = await stubConsole(page, options);
  await page.route(/\/api\/accounts\/tenant-admin\/analytics/, (route) => route.fulfill({ json: series }));
  await page.route(/\/api\/ledger\/ops\/items/, (route) => route.fulfill({ json: opsItems }));
  await page.route(/\/api\/ledger\/ops\/summary$/, (route) => route.fulfill({ json: { open: 1, inProgress: 1, overdue: 1, resolved: 0, resolvedInTime: 0 } }));
  await page.goto(url);
  return stubbed;
}

async function accessible(page: Page, label: string) {
  for (const scheme of ["light", "dark"] as const) {
    await page.emulateMedia({ colorScheme: scheme });
    await page.waitForTimeout(300);
    const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(result.violations.map((v) => `${label}, ${scheme}: ${v.id} at ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
  }
  await page.emulateMedia({ colorScheme: "light" });
}

const fitsTheWidth = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);
const clipped = (page: Page) =>
  page.evaluate(() => {
    const bad: string[] = [];
    for (const el of document.querySelectorAll("main *")) {
      const style = getComputedStyle(el);
      if (!(el as HTMLElement).innerText?.trim() || el.closest(".sr")) continue;
      const hidden = ["hidden", "clip"].includes(style.overflowX);
      if (hidden && style.textOverflow !== "ellipsis" && el.scrollWidth > el.clientWidth + 1) bad.push(`${el.tagName.toLowerCase()}.${el.className} "${(el as HTMLElement).innerText.slice(0, 40)}"`);
    }
    return bad;
  });
const labelOf = (cell: Locator) => cell.evaluate((el) => getComputedStyle(el, "::before").content);
const silentLabel = (label: string) => `"${label}" / ""`;
const shown = (cell: Locator) => cell.evaluate((el) => {
  const box = el.getBoundingClientRect();
  return box.width > 0 && box.height > 0 && box.left >= 0 && box.right <= window.innerWidth && el.scrollWidth <= el.clientWidth + 1;
});

async function withinReach(page: Page, group: Locator) {
  const items = group.getByRole("button");
  for (let i = 0; i < (await items.count()); i++) {
    const box = (await items.nth(i).boundingBox())!;
    expect(box.x, `${await items.nth(i).innerText()} starts on screen`).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width, `${await items.nth(i).innerText()} ends on screen`).toBeLessThanOrEqual(page.viewportSize()!.width);
    expect(box.height).toBeGreaterThanOrEqual(44);
  }
}

for (const [width, viewport] of phones) {
  test.describe(`phone rules at ${width} px`, () => {
    test.beforeEach(async ({ page }) => page.setViewportSize(viewport));

    test("the account list restacks each row with labels and keeps the currency", async ({ page }) => {
      const stubbed = await open(page, "/#/", { accounts });
      const table = page.getByRole("table", { name: "Contas neste aparelho" });
      await expect(table.getByRole("row")).toHaveCount(3);
      await expect(table.getByRole("columnheader", { name: "Moeda" })).toHaveCount(1);
      for (const row of await table.locator("tbody tr").all()) {
        const currency = row.locator("td").nth(1);
        await expect(currency).toBeVisible();
        await expect(currency).toContainText("BRL");
        expect(await labelOf(currency)).toBe(silentLabel("Moeda"));
        const balance = row.locator("td").nth(3);
        expect(await labelOf(balance)).toBe(silentLabel("Saldo"));
        expect(await shown(balance)).toBe(true);
        const more = row.getByRole("button", { name: /Mais ações/ });
        expect((await more.boundingBox())!.height).toBeGreaterThanOrEqual(44);
      }
      expect(await fitsTheWidth(page)).toBe(true);
      expect(await clipped(page)).toEqual([]);
      await accessible(page, `accounts ${width}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("the statement keeps the time of every movement and the drawer keeps every posting's account", async ({ page }) => {
      const stubbed = await open(page, `/#/accounts/${CURRENT}`, { accounts, engineering: true });
      const metas = page.locator(".statement .meta");
      await expect(metas.first()).toBeVisible();
      for (const meta of await metas.all()) {
        await expect(meta).toHaveText(/\d{2}:\d{2}:\d{2}/);
        expect(await shown(meta)).toBe(true);
      }
      expect(await fitsTheWidth(page)).toBe(true);
      expect(await clipped(page)).toEqual([]);

      await page.locator("button.tx").first().click();
      const drawer = page.getByTestId("line-drawer");
      const names = drawer.locator(".lg-name");
      await expect(names).toHaveCount(2);
      await expect(names.first()).toContainText("•••• 4242");
      await names.first().scrollIntoViewIfNeeded();
      for (const name of await names.all()) expect(await shown(name)).toBe(true);
      await accessible(page, `drawer ${width}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("analytics restacks its weekly table and keeps every movement type within reach", async ({ page }) => {
      const stubbed = await open(page, "/#/analytics", { accounts, roles: ["admin"] });
      const table = page.getByTestId("analytics-table");
      await expect(table.getByRole("row")).toHaveCount(5);
      await withinReach(page, page.getByRole("group", { name: "Tipo de movimentação" }));
      const first = table.locator("tbody tr").first();
      expect(await labelOf(first.getByRole("cell").nth(0))).toBe(silentLabel("Este ano"));
      expect(await labelOf(first.getByRole("cell").nth(1))).toBe(silentLabel("Um ano antes"));
      expect(await labelOf(first.getByRole("cell").nth(2))).toBe(silentLabel("Variação"));
      for (const cell of await table.getByRole("cell").all()) expect(await shown(cell)).toBe(true);
      expect(await fitsTheWidth(page)).toBe(true);
      expect(await clipped(page)).toEqual([]);
      await accessible(page, `analytics ${width}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("the operations queue keeps every filter and each item's deadline on screen", async ({ page }) => {
      const stubbed = await open(page, "/#/operations", { accounts, roles: ["operator"] });
      await expect(page.locator(".ops-item")).toHaveCount(2);
      await withinReach(page, page.getByRole("group", { name: "Mostrar" }));
      for (const badge of await page.locator(".ops-head .badge").all()) expect(await shown(badge)).toBe(true);
      expect(await fitsTheWidth(page)).toBe(true);
      expect(await clipped(page)).toEqual([]);
      await accessible(page, `operations ${width}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("one thumb reaches the menu from the bottom of a long screen and the sheet closes on the way out", async ({ page }) => {
      const stubbed = await open(page, `/#/accounts/${CURRENT}`, { accounts });
      await expect(page.locator(".statement")).toBeVisible();
      await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
      const menu = page.getByRole("button", { name: "Menu" });
      await expect(menu).toBeInViewport();
      expect((await menu.boundingBox())!.height).toBeGreaterThanOrEqual(44);
      await menu.click();
      const sheet = page.getByRole("dialog", { name: "Menu" });
      const links = sheet.getByRole("navigation", { name: "Principal" }).getByRole("link");
      for (const link of await links.all()) expect((await link.boundingBox())!.height).toBeGreaterThanOrEqual(44);
      await sheet.getByRole("link", { name: "Transferências" }).click();
      await expect(sheet).toHaveCount(0);
      await expect(page.getByRole("heading", { name: "Mover dinheiro entre contas" })).toBeVisible();
      expect(stubbed.unexpected).toEqual([]);
    });
  });
}

test("on a desktop the tables keep their header row and the labels stay out of the cells", async ({ page }) => {
  await page.setViewportSize(desktop);
  const stubbed = await open(page, "/#/", { accounts });
  const table = page.getByRole("table", { name: "Contas neste aparelho" });
  await expect(table.getByRole("columnheader", { name: "Moeda" })).toBeVisible();
  expect(await labelOf(table.locator("tbody tr").first().locator("td").nth(1))).toBe("none");
  expect(stubbed.unexpected).toEqual([]);
});
