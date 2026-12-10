import { expect, test as base, type Page } from "@playwright/test";

const accounts = "http://localhost:5080";
const identity = "http://localhost:5088";

const test = base.extend<{ account: string }>({
  account: [
    async ({ page, request }, use) => {
      const email = `layout-${crypto.randomUUID().slice(0, 8)}@example.com`;
      const password = `e2e ${crypto.randomUUID()}`;
      await request.post(`${identity}/customers`, { data: { email, password } });
      const login = await (await request.post(`${identity}/sessions`, { data: { email, password } })).json();
      const headers = { Authorization: `Bearer ${login.accessToken}`, "Idempotency-Key": crypto.randomUUID() };
      const opened = await request.post(`${accounts}/accounts`, { headers, data: { holderId: login.customerId, currency: "BRL" } });
      const id = (await opened.json()).accountId as string;
      await request.post(`${accounts}/accounts/${id}/deposits`, { headers: { ...headers, "Idempotency-Key": crypto.randomUUID() }, data: { amount: 1234.5 } });
      const session = { token: login.accessToken, customerId: login.customerId, email, expiresAt: Date.now() + 25 * 60_000 };
      await page.addInitScript((value) => {
        sessionStorage.setItem("lab.session", JSON.stringify(value));
        localStorage.setItem("lab.locale", "pt-BR");
        localStorage.setItem("lab.engineering", "1");
      }, session);
      await use(id);
    },
    { auto: true },
  ],
});

const edges = (page: Page) =>
  page.evaluate(() => {
    const box = (el: Element | null) => (el ? el.getBoundingClientRect() : undefined);
    const main = document.querySelector("main .wrap") as HTMLElement;
    const pad = parseFloat(getComputedStyle(main).paddingLeft);
    const padR = parseFloat(getComputedStyle(main).paddingRight);
    const m = main.getBoundingClientRect();
    const title = box(document.querySelector("main h1"));
    const tabs = box(document.querySelector("main [role=tablist]"));
    const first = box(document.querySelector("main .wrap .grid, main .wrap .page-head ~ *, main .wrap > section, main .wrap > form"));
    const aside = box(document.querySelector("main .col-aside"));
    const search = box(document.querySelector(".cmd-trigger"));
    return {
      left: m.left + pad,
      right: m.right - padR,
      title: title?.left,
      tabs: tabs?.left,
      first: first?.left,
      asideRight: aside?.right,
      searchRight: search?.right,
    };
  });

const clipped = (page: Page) =>
  page.evaluate(() => {
    const bad: string[] = [];
    for (const el of document.querySelectorAll("main *")) {
      const style = getComputedStyle(el);
      if (!(el as HTMLElement).innerText?.trim() || el.closest(".sr")) continue;
      const hidden = ["hidden", "clip"].includes(style.overflowX);
      if (hidden && style.textOverflow !== "ellipsis" && el.scrollWidth > el.clientWidth + 1) bad.push(`${el.className} "${(el as HTMLElement).innerText.slice(0, 40)}"`);
    }
    return bad;
  });

const screens = (id: string): [string, string][] => [
  ["home", "/#/"],
  ["account", `/#/accounts/${id}`],
  ["transfers", "/#/transfers"],
  ["orders", "/#/orders"],
  ["stock", "/#/stock"],
  ["privacy", "/#/privacy"],
  ["workshop", "/#/workshop"],
  ["security", "/#/security"],
];

for (const [width, height] of [[1440, 900], [1024, 800]] as const) {
  test(`one left edge and one right edge on every screen at ${width}px`, async ({ page, account }) => {
    await page.setViewportSize({ width, height });
    for (const [name, url] of screens(account)) {
      await page.goto(url);
      await page.reload();
      await expect(page.locator("main h1")).toBeVisible();
      await page.waitForTimeout(400);
      const e = await edges(page);
      expect(e.title, `${name}: title`).toBeCloseTo(e.left, 0);
      if (e.tabs !== undefined) expect(e.tabs, `${name}: tabs`).toBeCloseTo(e.left, 0);
      if (e.first !== undefined) expect(e.first, `${name}: first block`).toBeCloseTo(e.left, 0);
      expect(Math.abs((e.searchRight ?? e.right) - e.right), `${name}: search right edge`).toBeLessThanOrEqual(0.5);
      if (e.asideRight !== undefined && width >= 1100) expect(Math.abs(e.asideRight - e.right), `${name}: aside right edge`).toBeLessThanOrEqual(0.5);
      expect(await clipped(page), `${name}: clipped text`).toEqual([]);
    }
  });
}

test("no screen scrolls sideways at 360px and the sidebar becomes a sheet", async ({ page, account }) => {
  await page.setViewportSize({ width: 360, height: 760 });
  for (const [name, url] of screens(account)) {
    await page.goto(url);
    await page.reload();
    await expect(page.locator("main h1")).toBeVisible();
    await page.waitForTimeout(300);
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow, `${name}: horizontal overflow`).toBeLessThanOrEqual(0);
    expect(await clipped(page), `${name}: clipped text`).toEqual([]);
  }
  await expect(page.locator(".side")).toBeHidden();
  await page.getByRole("button", { name: /menu/i }).first().click();
  await expect(page.getByRole("navigation", { name: "Principal" })).toBeVisible();
});
