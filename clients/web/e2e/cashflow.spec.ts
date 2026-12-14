import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { registerAndSignIn, throughBff } from "./bff";

const day = 86_400_000;
const frozenNow = Date.parse("2026-12-09T12:00:00Z");
const savings = "11111111-2222-4333-8444-555555555555";
const stranger = "99999999-8888-4777-8666-555555555555";

interface Row {
  ago: number;
  amount: number;
  kind: string;
  reference?: string;
  counterparty?: string;
  merchant?: string;
}

const rows: Row[] = [
  { ago: 56, amount: 1000, kind: "deposit", reference: "Transfer from Bank" },
  { ago: 50, amount: -64.9, kind: "card-purchase", merchant: "Corner Coffee" },
  { ago: 44, amount: -300, kind: "transfer-out", reference: "seed:a:debit", counterparty: savings },
  { ago: 40, amount: 2500, kind: "deposit", reference: "Salary" },
  { ago: 35, amount: -820, kind: "withdrawal" },
  { ago: 28, amount: 30, kind: "deposit", reference: "seed:z:credit", counterparty: stranger },
  { ago: 27, amount: -45, kind: "transfer-out", reference: "seed:b:debit", counterparty: stranger },
  { ago: 20, amount: 500, kind: "deposit", reference: "Refund" },
  { ago: 20, amount: -500, kind: "withdrawal" },
  { ago: 12, amount: -20, kind: "transfer-out", reference: "x:debit-source:debit", counterparty: stranger },
  { ago: 12, amount: 20, kind: "deposit", reference: "x:debit-source:refund" },
  { ago: 6, amount: 1800, kind: "deposit", reference: "Salary" },
  { ago: 2, amount: -212.4, kind: "card-purchase", merchant: "Market Hall" },
  { ago: 0.0007, amount: -9.99, kind: "card-purchase", merchant: "Kiosk" },
];

test.use({ timezoneId: "UTC" });

interface Options {
  currency?: string;
  statementStatus?: number;
  statementDelayMs?: number;
  accountsStatus?: number;
  accountsDelayMs?: number;
}

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function openAccount(page: Page, data: Row[] = rows, locale: "pt-BR" | "en" = "en", options: Options = {}, ready = "[data-testid=cashflow], [data-testid=cashflow-empty]") {
  const user = await registerAndSignIn(page, "cash", locale);
  const opened = await throughBff(page.request).post("/api/accounts/accounts", { headers: { "Idempotency-Key": crypto.randomUUID() }, data: { holderId: user.customerId, currency: "BRL" } });
  const id = (await opened.json()).accountId as string;
  const now = frozenNow;
  await page.clock.setFixedTime(now);
  const first = data.length ? Math.max(...data.map((r) => r.ago)) : 0;
  const lines = [{ id: `${id}:0`, kind: "account-opened", eventType: "AccountOpened", amount: 0, at: new Date(now - (first + 0.2) * day).toISOString(), reference: null, merchant: null, counterpartyAccountId: null }];
  data.forEach((r, i) => lines.push({ id: `${id}:${i + 1}`, kind: r.kind, eventType: r.kind, amount: r.amount, at: new Date(now - r.ago * day).toISOString(), reference: (r.reference ?? null) as null, merchant: (r.merchant ?? null) as null, counterpartyAccountId: (r.counterparty ?? null) as null }));
  const balance = Math.round(lines.reduce((s, l) => s + l.amount, 0) * 100) / 100;
  const currency = options.currency ?? "BRL";
  await page.route(new RegExp(`/accounts/${id}/ledger`), (route) => route.fulfill({ json: { accountId: id, balance, version: lines.length - 1, currency, holderId: user.customerId } }));
  await page.route(new RegExp(`/accounts/${id}/statement`), async (route) => {
    if (options.statementDelayMs) await wait(options.statementDelayMs);
    if (options.statementStatus && options.statementStatus >= 400) return route.fulfill({ status: options.statementStatus, contentType: "application/problem+json", body: JSON.stringify({ title: "internal", status: options.statementStatus }) });
    return route.fulfill({ json: { accountId: id, balance, lines } });
  });
  await page.route(/\/api\/accounts\/accounts$/, async (route) => {
    if (options.accountsDelayMs) await wait(options.accountsDelayMs);
    if (options.accountsStatus && options.accountsStatus >= 400) return route.fulfill({ status: options.accountsStatus, contentType: "application/problem+json", body: JSON.stringify({ title: "internal", status: options.accountsStatus }) });
    return route.fulfill({ json: { accounts: [{ accountId: id, currency, tenantId: "br" }, { accountId: savings, currency, tenantId: "br" }] } });
  });
  await page.goto(`/#/accounts/${id}`);
  await page.reload();
  await page.locator(ready).first().waitFor();
  return id;
}

const spoken = async (page: Page): Promise<string> => (await page.getByTestId("cashflow-chart").getAttribute("aria-valuetext")) ?? "";

const text = async (page: Page, testId: string) => ((await page.getByTestId(testId).textContent()) ?? "").replace(/\s/g, " ");

async function violations(page: Page): Promise<string[]> {
  await page.waitForTimeout(500);
  const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  return result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`);
}

test("the flow view is the default and the ledger chart waits behind the Ledger toggle", async ({ page }) => {
  await openAccount(page);
  await expect(page.getByRole("heading", { name: "Money in and out" })).toBeVisible();
  await expect(page.getByTestId("balance-chart")).toHaveCount(0);
  await page.getByRole("button", { name: "Ledger", exact: true }).click();
  await expect(page.getByTestId("balance-chart")).toBeVisible();
  await expect(page.getByTestId("chart-summary")).toBeVisible();
  await expect(page.getByTestId("cashflow")).toHaveCount(0);
  await page.getByRole("button", { name: "Flow", exact: true }).click();
  await expect(page.getByTestId("cashflow")).toBeVisible();
});

test("money in counts only credits from outside, money out only debits to outside, and the help text says so", async ({ page }) => {
  await openAccount(page);
  expect(await text(page, "cashflow-in")).toMatch(/4,830\.00/);
  expect(await text(page, "cashflow-out")).toMatch(/1,652\.29/);
  expect(await text(page, "cashflow-net")).toMatch(/\+.*3,177\.71/);
  await expect(page.getByTestId("cashflow-state")).toContainText("Left over");
  await expect(page.getByTestId("cashflow-help")).toContainText("only money that came from outside");
  await expect(page.getByTestId("cashflow-help")).toContainText("Transfers between your own accounts");
  await expect(page.getByTestId("cashflow-help")).toContainText("opening balance");
  await page.getByTestId("cashflow-rec").locator("summary").click();
  await expect(page.getByTestId("cashflow-rec-state")).toContainText("Matches the account balance");
  expect(await text(page, "cashflow-rec")).toMatch(/3,877\.71/);
  expect(await text(page, "cashflow-rec")).toMatch(/Opening balance.*1,000\.00/);
});

test("the keyboard changes the week and the slider value text says which one", async ({ page }) => {
  await openAccount(page);
  const chart = page.getByTestId("cashflow-chart");
  await chart.focus();
  await expect(chart).toBeFocused();
  await expect(chart).toHaveAttribute("role", "slider");
  await expect(page.getByTestId("cashflow-live")).toHaveCount(0);
  const before = await spoken(page);
  await page.keyboard.press("ArrowLeft");
  const left = await spoken(page);
  expect(left).not.toBe(before);
  await expect(page.getByTestId("cashflow-bubble-title")).not.toHaveText("");
  await page.keyboard.press("Home");
  const first = await spoken(page);
  await page.keyboard.press("End");
  const last = await spoken(page);
  expect(new Set([before, first, last]).size).toBe(3);
  expect(last).toContain("partial");
  await page.keyboard.press("ArrowRight");
  expect(await spoken(page)).toBe(last);
  const table = page.getByTestId("cashflow-table");
  expect(await table.getByRole("row").count()).toBeGreaterThan(8);
  await expect(table.locator("tr[aria-current=true]")).toHaveCount(1);
});

test("the selected week label is always drawn and bold, on desktop and on a phone", async ({ page }) => {
  await openAccount(page);
  const chart = page.getByTestId("cashflow-chart");
  for (const size of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(size);
    await chart.focus();
    await page.keyboard.press("Home");
    const count = await page.locator(".cf-table, [data-testid=cashflow-table] tbody tr").count();
    for (let i = 0; i < count; i++) {
      const selected = page.locator(".cf-xlab[data-selected=true]");
      await expect(selected).toHaveCount(1);
      expect(await selected.evaluate((el) => Number(getComputedStyle(el).fontWeight))).toBeGreaterThanOrEqual(600);
      await page.keyboard.press("ArrowRight");
    }
  }
});

test("week and month views, each with its own table", async ({ page }) => {
  await openAccount(page);
  const weeks = await page.getByTestId("cashflow-table").getByRole("row").count();
  await page.getByRole("button", { name: "Month", exact: true }).click();
  const months = await page.getByTestId("cashflow-table").getByRole("row").count();
  expect(months).toBeLessThan(weeks);
  expect(months).toBe(1 + 3);
  await expect(page.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", /\d{4}/);
  expect(await text(page, "cashflow-in")).toMatch(/4,830\.00/);
  await page.getByRole("button", { name: "Week", exact: true }).click();
  expect(await page.getByTestId("cashflow-table").getByRole("row").count()).toBe(weeks);
});

test("clicking or tapping a column selects its week, and a drag moves the selection", async ({ page }) => {
  await openAccount(page);
  await page.getByTestId("cashflow-col-1").click({ force: true });
  const second = await spoken(page);
  await page.getByTestId("cashflow-col-3").click({ force: true });
  expect(await spoken(page)).not.toBe(second);
  const box = (await page.getByTestId("cashflow-chart").boundingBox())!;
  const c0 = (await page.getByTestId("cashflow-col-0").boundingBox())!;
  const c5 = (await page.getByTestId("cashflow-col-5").boundingBox())!;
  await page.mouse.move(c0.x + c0.width / 2, box.y + 150);
  await page.mouse.down();
  await page.mouse.move(c5.x + c5.width / 2, box.y + 150, { steps: 6 });
  await page.mouse.up();
  await expect(page.locator("[data-testid=cashflow-table] tr[aria-current=true] th")).toHaveText(await page.locator("[data-testid=cashflow-table] tbody tr").nth(5).locator("th").innerText());
});

const sizes = [{ width: 1440, height: 900 }, { width: 1000, height: 800 }, { width: 768, height: 900 }, { width: 600, height: 900 }, { width: 414, height: 844 }, { width: 390, height: 844 }, { width: 360, height: 800 }, { width: 320, height: 700 }];

test("every week is drawn at every width, columns are measured as they really are, and a tap lands on the nearest week", async ({ page }) => {
  await openAccount(page);
  const total = (await page.getByTestId("cashflow-table").getByRole("row").count()) - 1;
  for (const size of sizes) {
    await page.setViewportSize(size);
    await expect.poll(async () => page.locator("[data-testid^=cashflow-col-]").count(), { message: `columns at ${size.width}` }).toBe(total);
    await page.waitForTimeout(250);
    await expect(page.getByTestId("cashflow-range")).toHaveCount(0);
    const m = await page.evaluate(() => {
      const plot = document.querySelector("[data-testid=cashflow-chart]")!.getBoundingClientRect();
      const widths = [...document.querySelectorAll("[data-testid^=cashflow-col-]")].map((e) => e.getBoundingClientRect().width);
      return { plot: plot.width, widths, page: document.documentElement.scrollWidth - document.documentElement.clientWidth };
    });
    expect(m.page, `overflow at ${size.width}`).toBeLessThanOrEqual(0);
    expect(Math.min(...m.widths), JSON.stringify(m)).toBeGreaterThanOrEqual(24);
    expect(Math.max(...m.widths) - Math.min(...m.widths)).toBeLessThan(0.5);
    if (size.width >= 600) expect(Math.min(...m.widths)).toBeGreaterThanOrEqual(44);
    for (const id of ["cashflow-prev", "cashflow-next"]) {
      const b = (await page.getByTestId(id).boundingBox())!;
      expect(b.width).toBeGreaterThanOrEqual(44);
      expect(b.height).toBeGreaterThanOrEqual(44);
    }
    await page.getByTestId("cashflow-chart").evaluate((el) => el.scrollIntoView({ block: "center" }));
    await page.waitForTimeout(100);
    const chart = (await page.getByTestId("cashflow-chart").boundingBox())!;
    for (const i of [0, 3, total - 1]) {
      const col = (await page.getByTestId(`cashflow-col-${i}`).boundingBox())!;
      const y = chart.y + chart.height * 0.55;
      for (const dx of [-0.4, 0, 0.4]) {
        await page.mouse.click(col.x + col.width / 2 + dx * col.width, y);
        await expect(page.locator("[data-testid=cashflow-table] tr[aria-current=true]"), `width ${size.width} col ${i} dx ${dx}`).toHaveJSProperty("rowIndex", i + 1);
      }
    }
  }
});

test("on a phone all nine weeks are drawn with no pager line, the axis labels stay on one line, and previous and next walk through every week", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await openAccount(page);
  await expect(page.getByTestId("cashflow-range")).toHaveCount(0);
  await expect(page.getByText(/Showing \d+ of \d+/)).toHaveCount(0);
  const drawn = await page.locator("[data-testid^=cashflow-col-]").count();
  const total = (await page.getByTestId("cashflow-table").getByRole("row").count()) - 1;
  expect(drawn).toBe(total);
  const labels = await page.locator(".cf-xlab").evaluateAll((els) => els.map((e) => ({ text: e.textContent ?? "", height: e.getBoundingClientRect().height, left: e.getBoundingClientRect().left, right: e.getBoundingClientRect().right, top: e.getBoundingClientRect().top })));
  for (const l of labels) expect(l.height, JSON.stringify(l)).toBeLessThanOrEqual(17);
  const days = labels.filter((l) => /^\d+\*?$/.test(l.text.trim()));
  for (let i = 1; i < days.length; i++) expect(days[i]!.left - days[i - 1]!.right, JSON.stringify(days)).toBeGreaterThanOrEqual(3);
  expect(labels.some((l) => l.text.includes("*"))).toBe(true);
  const seen = new Set<string>();
  await page.getByTestId("cashflow-chart").focus();
  await page.keyboard.press("Home");
  for (let i = 0; i < total; i++) {
    seen.add(await spoken(page));
    await expect(page.locator(".cf-xlab[data-selected=true]")).toHaveCount(1);
    if (i < total - 1) await page.getByTestId("cashflow-next").click();
  }
  expect(seen.size).toBe(total);
});

const thirteen: Row[] = (() => {
  const out: Row[] = [{ ago: 94, amount: 3000, kind: "deposit", reference: "Transfer from Bank" }];
  for (let w = 13; w >= 0; w--) {
    out.push({ ago: w * 7 + 3, amount: 1500 + ((w * 377) % 900), kind: "deposit", reference: "Salary" });
    out.push({ ago: w * 7 + 1, amount: -(900 + ((w * 211) % 1100)), kind: "card-purchase", merchant: "Market" });
  }
  return out;
})();

for (const width of [390, 360, 320]) {
  test(`13 weeks at ${width}px: all drawn, no horizontal scroll, labels thinned and never wrapped or overlapping`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 });
    await openAccount(page, thirteen);
    expect(await page.locator("[data-testid^=cashflow-col-]").count()).toBe(13);
    await expect(page.getByTestId("cashflow-range")).toHaveCount(0);
    await page.waitForTimeout(250);
    const m = await page.evaluate(() => {
      const plot = document.querySelector("[data-testid=cashflow-chart]")!.getBoundingClientRect();
      const labels = [...document.querySelectorAll(".cf-xlab")].map((e) => { const r = e.getBoundingClientRect(); return { text: e.textContent ?? "", left: r.left, right: r.right, top: r.top, height: r.height }; });
      const marks = [...document.querySelectorAll("[data-marker=in]")].map((e) => e.getBoundingClientRect());
      return { page: document.documentElement.scrollWidth - document.documentElement.clientWidth, plotLeft: plot.left, plotRight: plot.right, labels, markLeft: Math.min(...marks.map((r) => r.left)), markRight: Math.max(...marks.map((r) => r.right)), band: document.querySelector("[data-testid=cashflow-col-0]")!.getBoundingClientRect().width };
    });
    expect(m.page, JSON.stringify(m)).toBeLessThanOrEqual(0);
    expect(m.markLeft).toBeGreaterThanOrEqual(m.plotLeft - 1);
    expect(m.markRight).toBeLessThanOrEqual(m.plotRight + 1);
    expect(m.band).toBeGreaterThan(14);
    const row = m.labels.filter((l) => l.height <= 17 && !/^[A-Za-z]{3,}$/.test(l.text.trim()));
    expect(row.length).toBeGreaterThanOrEqual(5);
    if (width <= 320) expect(row.length).toBeLessThan(13);
    for (const l of m.labels) {
      expect(l.height, JSON.stringify(l)).toBeLessThanOrEqual(17);
      expect(l.left).toBeGreaterThanOrEqual(m.plotLeft - 1);
      expect(l.right).toBeLessThanOrEqual(m.plotRight + 1);
    }
    const sameLine = row.filter((l) => Math.abs(l.top - row[0]!.top) < 2).sort((a, b) => a.left - b.left);
    for (let i = 1; i < sameLine.length; i++) expect(sameLine[i]!.left - sameLine[i - 1]!.right, JSON.stringify(sameLine)).toBeGreaterThanOrEqual(2);
      await page.getByTestId("cashflow-chart").focus();
    await page.keyboard.press("Home");
    const seen = new Set<string>();
    for (let i = 0; i < 13; i++) {
      seen.add(await spoken(page));
      await page.keyboard.press("ArrowRight");
    }
    expect(seen.size).toBe(13);
  });
}

test("the chart slider announces the selected week and its values on focus, the axis is hidden from the accessibility tree, and the focus ring hugs the plot", async ({ page }) => {
  await openAccount(page);
  const chart = page.getByTestId("cashflow-chart");
  await chart.focus();
  await expect(chart).toHaveAttribute("role", "slider");
  await expect(chart).toHaveAttribute("aria-label", "Money in and out by week");
  await expect(chart).toHaveAttribute("aria-orientation", "horizontal");
  const total = (await page.getByTestId("cashflow-table").getByRole("row").count()) - 1;
  await expect(chart).toHaveAttribute("aria-valuemin", "1");
  await expect(chart).toHaveAttribute("aria-valuemax", String(total));
  const label = await spoken(page);
  const now = Number(await chart.getAttribute("aria-valuenow"));
  expect(label).toMatch(/^.* to .*: money in .*money out .*net/);
  await page.keyboard.press("ArrowLeft");
  expect(await spoken(page)).not.toBe(label);
  expect(Number(await chart.getAttribute("aria-valuenow"))).toBe(now - 1);
  const hint = await page.evaluate(() => document.getElementById(document.querySelector("[data-testid=cashflow-chart]")!.getAttribute("aria-describedby")!)?.textContent);
  expect(hint).toContain("arrow keys");
  const hidden = await page.locator(".cf-xlab, .cf-ylab, .cf-netlab, .cf-endlab").evaluateAll((els) => els.every((e) => e.getAttribute("aria-hidden") === "true"));
  expect(hidden).toBe(true);
  const ring = await page.evaluate(() => {
    const el = document.querySelector<HTMLElement>("[data-testid=cashflow-chart]")!;
    const r = document.querySelector(".cf-focus")!;
    const box = el.getBoundingClientRect();
    const rb = r.getBoundingClientRect();
    return { outline: getComputedStyle(el).outlineStyle, opacity: getComputedStyle(r).opacity, stroke: getComputedStyle(r).stroke, insetLeft: rb.left - box.left, insetBottom: box.bottom - rb.bottom, ringH: rb.height, boxH: box.height };
  });
  expect(ring.outline).toBe("none");
  expect(Number(ring.opacity)).toBe(1);
  expect(ring.ringH).toBeLessThan(ring.boxH * 0.85);
  expect(ring.insetBottom).toBeGreaterThan(20);
  await page.mouse.click(10, 10);
  await expect.poll(async () => Number(await page.locator(".cf-focus").evaluate((r) => getComputedStyle(r).opacity))).toBe(0);
  expect(await violations(page)).toEqual([]);
});

test("a week where money in equals money out says it broke even, with a neutral mark and a fifth legend key", async ({ page }) => {
  await openAccount(page, [
    { ago: 30, amount: 800, kind: "deposit", reference: "Transfer from Bank" },
    { ago: 20, amount: 400, kind: "deposit", reference: "Salary" },
    { ago: 19, amount: -400, kind: "withdrawal" },
    { ago: 9, amount: 100, kind: "deposit", reference: "Gift" },
  ]);
  await expect(page.getByTestId("legend-even")).toHaveText("Broke even");
  const chart = page.getByTestId("cashflow-chart");
  await chart.focus();
  await page.keyboard.press("Home");
  let found = false;
  for (let i = 0; i < 8 && !found; i++) {
    if ((await spoken(page)).endsWith("broke even.")) found = true;
    else await page.keyboard.press("ArrowRight");
  }
  expect(found).toBe(true);
  await expect(page.locator(".cf-bubble .cf-state")).toHaveAttribute("data-state", "even");
  await expect(page.locator(".cf-bubble .cf-state")).toContainText("Broke even");
  expect(await page.locator(".cf-net[data-net=zero]").count()).toBeGreaterThan(0);
  const live = await spoken(page);
  expect(live).toMatch(/net \$?[^,]*0\.00, broke even\.$|net .*0\.00, broke even\.$/);
  const table = await page.getByTestId("cashflow-table").locator("tbody tr td:last-child").allTextContents();
  expect(table).toContain("Broke even");
});

test("month view: only the segment that reaches the month still running is dotted, the complete one stays solid", async ({ page }) => {
  await openAccount(page);
  await page.getByRole("button", { name: "Month", exact: true }).click();
  const m = await page.evaluate(() => ({
    months: document.querySelectorAll("[data-testid=cashflow-table] tbody tr").length,
    solidIn: document.querySelectorAll(".cf-line-in").length,
    dottedIn: document.querySelectorAll(".cf-line-in-partial").length,
    solidOut: document.querySelectorAll(".cf-line-out").length,
    dottedOut: document.querySelectorAll(".cf-line-out-partial").length,
  }));
  expect(m.months).toBe(3);
  expect(m.solidIn).toBeGreaterThanOrEqual(1);
  expect(m.solidOut).toBeGreaterThanOrEqual(1);
  expect(m.dottedIn).toBe(1);
  expect(m.dottedOut).toBe(1);
});

test("the focused previous and next buttons keep focus when they reach the end", async ({ page }) => {
  await openAccount(page);
  const next = page.getByTestId("cashflow-next");
  const prev = page.getByTestId("cashflow-prev");
  const active = () => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset.testid ?? document.activeElement?.tagName);
  await next.focus();
  for (let i = 0; i < 14; i++) await page.keyboard.press("Enter");
  await expect(next).toHaveAttribute("aria-disabled", "true");
  expect(await active()).toBe("cashflow-next");
  await prev.focus();
  for (let i = 0; i < 20; i++) await page.keyboard.press("Enter");
  await expect(prev).toHaveAttribute("aria-disabled", "true");
  expect(await active()).toBe("cashflow-prev");
  expect(await prev.evaluate((el) => (el as HTMLButtonElement).disabled)).toBe(false);
  await next.focus();
  await page.keyboard.press("Enter");
  await expect(prev).not.toHaveAttribute("aria-disabled", "true");
});

test("pressing previous or next announces the new week through a polite status region", async ({ page }) => {
  await openAccount(page);
  const live = page.getByTestId("cashflow-selection-live");
  await expect(live).toHaveAttribute("aria-live", "polite");
  await page.getByTestId("cashflow-prev").focus();
  await page.keyboard.press("Enter");
  const value = await page.getByTestId("cashflow-chart").getAttribute("aria-valuetext");
  await expect(live).toHaveText(value ?? "");
  expect(value).toBeTruthy();
  await page.getByTestId("cashflow-next").focus();
  await page.keyboard.press("Enter");
  const next = await page.getByTestId("cashflow-chart").getAttribute("aria-valuetext");
  expect(next).not.toBe(value);
  await expect(live).toHaveText(next ?? "");
});

test("when money in and out nearly tie the two markers are pulled 12px apart, so both stay visible", async ({ page }) => {
  await openAccount(page);
  const gaps = await page.evaluate(() => {
    const inn = [...document.querySelectorAll("[data-marker=in]")].map((c) => Number(c.getAttribute("cy")));
    const out = [...document.querySelectorAll("[data-marker=out]")].map((p) => {
      const ys = (p.getAttribute("points") ?? "").split(" ").map((pair) => Number(pair.split(",")[1]));
      return (Math.min(...ys) + Math.max(...ys)) / 2;
    });
    return inn.map((y, i) => Math.abs(y - out[i]!));
  });
  expect(gaps.some((g) => Math.abs(g - 12) < 0.6)).toBe(true);
  expect(Math.min(...gaps)).toBeGreaterThanOrEqual(11.4);
});

test("lines are straight, the current week is dotted with a hollow triangle", async ({ page }) => {
  await openAccount(page);
  const d = await page.locator(".cf-line-in, .cf-line-out, .cf-line-in-partial, .cf-line-out-partial").evaluateAll((els) => els.map((e) => e.getAttribute("d") ?? ""));
  expect(d.length).toBeGreaterThan(2);
  for (const path of d) expect(path).not.toMatch(/[CcQqSsTtAa]/);
  expect(await page.locator("[data-partial=true]").count()).toBeGreaterThan(0);
  expect(await page.locator(".cf-net-partial").count()).toBeGreaterThan(0);
});

test("the currency symbol is raised, small and spaced in the totals, and never under 11px", async ({ page }) => {
  for (const size of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(size);
    await openAccount(page, rows, "en");
    const m = await page.evaluate(() => {
      const el = document.querySelector("[data-testid=cashflow-in]")!;
      const cu = el.querySelector(".cu")!;
      const range = document.createRange();
      range.selectNodeContents(cu);
      const digits = document.createRange();
      let node: ChildNode | null = cu.nextSibling;
      while (node && !(node.nodeType === 3 && (node as Text).data.trim())) node = node.nextSibling;
      digits.selectNodeContents(node!);
      const small = [...document.querySelectorAll(".cf .cu, .cf .ce")].map((e) => parseFloat(getComputedStyle(e).fontSize));
      const symbolBox = range.getBoundingClientRect();
      const digitBox = digits.getBoundingClientRect();
      return {
        whole: parseFloat(getComputedStyle(el).fontSize),
        symbol: parseFloat(getComputedStyle(cu).fontSize),
        raised: (digitBox.top + digitBox.bottom) / 2 - (symbolBox.top + symbolBox.bottom) / 2,
        gap: digitBox.left - symbolBox.right,
        smallest: Math.min(...small),
        count: small.length,
      };
    });
    expect(m.symbol).toBeLessThan(m.whole * 0.6);
    expect(m.raised).toBeGreaterThan(1);
    expect(m.gap).toBeGreaterThanOrEqual(2.5);
    expect(m.count).toBeGreaterThan(8);
    expect(m.smallest).toBeGreaterThanOrEqual(10.99);
    await page.unrouteAll({ behavior: "ignoreErrors" });
  }
});

test("Portuguese: texts, week titles and money formats", async ({ page }) => {
  await openAccount(page, rows, "pt-BR");
  await expect(page.getByRole("heading", { name: "Entradas e saídas" })).toBeVisible();
  await expect(page.getByTestId("cashflow-help")).toContainText("só dinheiro que veio de fora");
  await expect(page.getByTestId("cashflow-state")).toContainText("Sobrou");
  expect(await text(page, "cashflow-in")).toMatch(/4\.830,00/);
  await expect(page.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", / a \d+ \w{3}: entradas/);
  await page.getByRole("button", { name: "Razão", exact: true }).click();
  await expect(page.getByTestId("ledger-hint")).toContainText("prova que ele bate");
});

test("an account with no movement says so instead of drawing an empty chart", async ({ page }) => {
  await openAccount(page, []);
  await expect(page.getByTestId("cashflow-empty")).toContainText("No money in or out yet");
  await expect(page.getByTestId("cashflow-chart")).toHaveCount(0);
});

test("no horizontal overflow on a phone", async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 800 });
  await openAccount(page);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
});

const bigRows: Row[] = [
  { ago: 56, amount: 12_000, kind: "deposit", reference: "Transfer from Bank" },
  { ago: 40, amount: 712_345.67, kind: "deposit", reference: "Contract" },
  { ago: 33, amount: -401_234.56, kind: "withdrawal" },
  { ago: 20, amount: 1_234_567.89, kind: "deposit", reference: "Sale" },
  { ago: 12, amount: -987_654.32, kind: "card-purchase", merchant: "Dealer" },
  { ago: 6, amount: 154_397.55, kind: "deposit", reference: "Bonus" },
  { ago: 2, amount: -88_000.01, kind: "withdrawal" },
];

for (const width of [320, 360, 390]) {
  for (const [locale, currency] of [["pt-BR", "USD"], ["en", "BRL"], ["pt-BR", "BRL"]] as const) {
    test(`six and seven digit amounts fit at ${width}px in ${locale} with ${currency}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 800 });
      await openAccount(page, bigRows, locale, { currency });
      await page.getByTestId("cashflow-chart").focus();
      await page.keyboard.press("End");
      await page.keyboard.press("ArrowLeft");
      await page.waitForTimeout(150);
      const m = await page.evaluate(() => {
        const doc = document.documentElement;
        const clipped = (el: Element) => el.scrollWidth - el.clientWidth;
        const plot = document.querySelector(".cf-plot")!.getBoundingClientRect();
        const bubble = document.querySelector(".cf-bubble")!.getBoundingClientRect();
        return {
          page: doc.scrollWidth - doc.clientWidth,
          kpis: [...document.querySelectorAll(".cf-kpi")].map(clipped),
          figs: [...document.querySelectorAll(".cf-kpi-fig")].map((e) => e.getBoundingClientRect().right - doc.clientWidth),
          figClip: [...document.querySelectorAll(".cf-kpi-fig")].map(clipped),
          bubbleLeft: bubble.left - plot.left,
          bubbleRight: bubble.right - plot.right,
          bubbleClip: clipped(document.querySelector(".cf-bubble")!),
          bubbleOverPage: bubble.right - doc.clientWidth,
          net: document.querySelector("[data-testid=cashflow-net]")!.textContent,
        };
      });
      expect(m.page, JSON.stringify(m)).toBeLessThanOrEqual(0);
      for (const v of m.kpis) expect(v, JSON.stringify(m)).toBeLessThanOrEqual(0);
      for (const v of m.figClip) expect(v, JSON.stringify(m)).toBeLessThanOrEqual(0);
      for (const v of m.figs) expect(v, JSON.stringify(m)).toBeLessThanOrEqual(0);
      expect(m.bubbleLeft, JSON.stringify(m)).toBeGreaterThanOrEqual(-1);
      expect(m.bubbleRight, JSON.stringify(m)).toBeLessThanOrEqual(1);
      expect(m.bubbleClip, JSON.stringify(m)).toBeLessThanOrEqual(0);
      expect(m.bubbleOverPage, JSON.stringify(m)).toBeLessThanOrEqual(0);
      expect(m.net).toMatch(/\d{3}[.,]\d{3}[.,]\d{2}/);
    });
  }
}

for (const scheme of ["light", "dark"] as const) {
  test(`axe and measured contrast pass in ${scheme}`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme });
    await openAccount(page);
    expect(await violations(page)).toEqual([]);
    await page.getByTestId("cashflow-chart").focus();
    await page.keyboard.press("ArrowLeft");
    expect(await violations(page)).toEqual([]);
    const ratios = await page.evaluate(() => {
      const canvas = document.createElement("canvas");
      canvas.width = canvas.height = 1;
      const ctx = canvas.getContext("2d", { willReadFrequently: true })!;
      const rgb = (layers: string[]): [number, number, number] => {
        ctx.clearRect(0, 0, 1, 1);
        for (const c of layers) {
          ctx.fillStyle = c;
          ctx.fillRect(0, 0, 1, 1);
        }
        const [r, g, b] = ctx.getImageData(0, 0, 1, 1).data;
        return [r!, g!, b!];
      };
      const lin = (v: number) => ((v / 255) <= 0.04045 ? v / 255 / 12.92 : (((v / 255) + 0.055) / 1.055) ** 2.4);
      const lum = ([r, g, b]: number[]) => 0.2126 * lin(r!) + 0.7152 * lin(g!) + 0.0722 * lin(b!);
      const ratio = (a: number[], b: number[]) => {
        const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x);
        return Math.round(((hi! + 0.05) / (lo! + 0.05)) * 100) / 100;
      };
      const css = (sel: string, prop: string) => getComputedStyle(document.querySelector(sel)!).getPropertyValue(prop);
      const surface = css(".cf-plot", "background-color") === "rgba(0, 0, 0, 0)" ? css(".cf-bubble", "background-color") : css(".cf-plot", "background-color");
      const raised = rgb([surface]);
      const stateIn = document.querySelector<HTMLElement>(".cf-state")!;
      const chipBg = getComputedStyle(stateIn).backgroundColor;
      const chip = rgb([surface, chipBg]);
      const out: Record<string, number> = {
        "line in vs surface": ratio(rgb([css(".cf-line-in", "stroke")]), raised),
        "line out vs surface": ratio(rgb([css(".cf-line-out", "stroke")]), raised),
        "marker in stroke vs surface": ratio(rgb([css(".cf-mark-in", "stroke")]), raised),
        "marker out stroke vs surface": ratio(rgb([css(".cf-mark-out", "stroke")]), raised),
        "total in text": ratio(rgb([css("[data-testid=cashflow-in]", "color")]), raised),
        "total out text": ratio(rgb([css("[data-testid=cashflow-out]", "color")]), raised),
        "chip text on chip": ratio(rgb([getComputedStyle(stateIn).color]), chip),
        "axis label": ratio(rgb([css(".cf-xlab", "color")]), raised),
        "net label": ratio(rgb([css(".cf-netlab", "color")]), raised),
        "help text": ratio(rgb([css(".cf-help", "color")]), raised),
      };
      return out;
    });
    console.log(scheme, JSON.stringify(ratios));
    for (const [name, value] of Object.entries(ratios)) {
      const needed = name.includes("line") || name.includes("marker") ? 3 : 4.5;
      expect(value, `${name} in ${scheme}`).toBeGreaterThanOrEqual(needed);
    }
  });
}

test("reduced motion removes the transitions", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await openAccount(page);
  const duration = await page.locator(".cf-rec-chev").evaluate((el) => parseFloat(getComputedStyle(el).transitionDuration));
  expect(duration).toBeLessThan(0.01);
});

test.describe("weeks follow the calendar of the person, not UTC", () => {
  test.use({ timezoneId: "America/Sao_Paulo" });

  test("a deposit made Sunday 11 PM in São Paulo (Monday 02:00 UTC) stays in the week that just ended", async ({ page }) => {
    const brt = 3 * 3_600_000;
    const shifted = new Date(frozenNow - brt);
    shifted.setUTCDate(shifted.getUTCDate() - 8);
    while (shifted.getUTCDay() !== 0) shifted.setUTCDate(shifted.getUTCDate() - 1);
    const sunday = Date.UTC(shifted.getUTCFullYear(), shifted.getUTCMonth(), shifted.getUTCDate(), 23, 0) + brt;
    const monday = sunday + 11 * 3_600_000;
    const ago = (ms: number) => (frozenNow - ms) / 86_400_000;
    await openAccount(page, [
      { ago: ago(sunday - 20 * 86_400_000), amount: 500, kind: "deposit", reference: "Transfer from Bank" },
      { ago: ago(sunday), amount: 111, kind: "deposit", reference: "Late Sunday" },
      { ago: ago(monday), amount: 222, kind: "deposit", reference: "Monday morning" },
    ], "en");
    const sundayDay = new Date(sunday - brt).getUTCDate();
    const mondayWeekEnd = new Date(sunday - brt + 7 * 86_400_000).getUTCDate();
    const rowsText = await page.locator("[data-testid=cashflow-table] tbody tr").evaluateAll((trs) => trs.map((tr) => ({ title: tr.querySelector("th")!.textContent ?? "", cells: [...tr.querySelectorAll("td")].map((td) => td.textContent ?? "") })));
    const late = rowsText.find((r) => /111\.00/.test(r.cells[0]!.replace(/\s/g, "")))!;
    const early = rowsText.find((r) => /222\.00/.test(r.cells[0]!.replace(/\s/g, "")))!;
    const endsOn = (day: number) => new RegExp(`(?:to|a) (?:[A-Za-z]{3} )?${day}(?: [A-Za-z]{3})?$`);
    expect(late.title).toMatch(endsOn(sundayDay));
    expect(early.title).toMatch(endsOn(mondayWeekEnd));
    expect(late.title).not.toBe(early.title);
    expect(late.cells[0]!.replace(/\s/g, "")).not.toMatch(/222/);
  });
});

test("when the statement fails and the ledger answers, the page stays up with the balance and a statement error, and retry only asks for the statement", async ({ page }) => {
  const failing: Options = { statementStatus: 500 };
  const requests: string[] = [];
  page.on("request", (r) => {
    if (/\/accounts\/[^/]+\/(ledger|statement)$/.test(new URL(r.url()).pathname)) requests.push(new URL(r.url()).pathname.split("/").pop()!);
  });
  await openAccount(page, rows, "en", failing, "[data-testid=statement-failed]");
  await expect(page.getByTestId("statement-failed")).toHaveAttribute("role", "alert");
  await expect(page.getByTestId("statement-failed")).toContainText("We could not load the statement");
  await expect(page.getByTestId("balance")).toBeVisible();
  await expect(page.getByRole("heading", { level: 1, name: "Your balance" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Transfer", exact: true })).toBeVisible();
  await expect(page.getByTestId("statement-down")).toHaveText("Statement unavailable");
  await expect(page.getByText("Syncing")).toHaveCount(0);
  await expect(page.getByText("Could not load this")).toHaveCount(0);
  await expect(page.getByText("No money in or out yet")).toHaveCount(0);
  await expect(page.getByText("No events yet.")).toHaveCount(0);
  await expect(page.getByTestId("cashflow-empty")).toHaveCount(0);
  await expect(page.getByRole("alert")).toHaveCount(1);
  expect(await violations(page)).toEqual([]);
  const before = { ledger: requests.filter((r) => r === "ledger").length, statement: requests.filter((r) => r === "statement").length };
  failing.statementStatus = undefined;
  await page.getByTestId("statement-failed").getByRole("button", { name: "Try again" }).click();
  await expect(page.getByTestId("cashflow")).toBeVisible();
  await expect(page.getByTestId("statement-failed")).toHaveCount(0);
  await expect(page.getByTestId("statement-down")).toHaveCount(0);
  expect(requests.filter((r) => r === "ledger").length).toBe(before.ledger);
  expect(requests.filter((r) => r === "statement").length).toBe(before.statement + 1);
});

for (const width of [390, 360, 320]) {
  test(`on a ${width}px phone the failed-list notice gives the text the full line and put Try again below it`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 });
    await openAccount(page, rows, "en", { accountsStatus: 500 }, "[data-testid=cashflow-own-failed]");
    const m = await page.evaluate(() => {
      const notice = document.querySelector("[data-testid=cashflow-own-failed]")!;
      const text = notice.querySelector(".inline-notice-text")!.getBoundingClientRect();
      const button = notice.querySelector("button")!.getBoundingClientRect();
      return { box: notice.getBoundingClientRect().width, text: text.width, textBottom: text.bottom, buttonTop: button.top, buttonHeight: button.height, scroll: document.documentElement.scrollWidth - document.documentElement.clientWidth };
    });
    expect(m.text, JSON.stringify(m)).toBeGreaterThan(m.box - 80);
    expect(m.buttonTop, JSON.stringify(m)).toBeGreaterThanOrEqual(m.textBottom);
    expect(m.buttonHeight).toBeGreaterThanOrEqual(44);
    expect(m.scroll).toBeLessThanOrEqual(0);
  });
}

test("while the list of own accounts is loading the figures are marked as updating, and they settle on the final numbers", async ({ page }) => {
  await openAccount(page, rows, "en", { accountsDelayMs: 1800 }, "[data-testid=cashflow-updating]");
  await expect(page.getByTestId("cashflow")).toHaveAttribute("data-provisional", "true");
  await expect(page.getByTestId("cashflow")).not.toHaveAttribute("aria-busy");
  await expect(page.getByTestId("cashflow-updating")).toContainText("Updating");
  await expect(page.getByTestId("cashflow-updating-live")).toContainText("The figures can change when this finishes");
  const opacity = await page.locator(".cf-kpi-fig, .cf-ylab, .cf-bubble, .cf-plot").evaluateAll((els) => els.map((el) => Number(getComputedStyle(el).opacity)));
  expect(Math.min(...opacity)).toBe(1);
  const provisionalOut = await text(page, "cashflow-out");
  expect(provisionalOut).toMatch(/1,952\.29/);
  await expect(page.getByTestId("cashflow-updating")).toHaveCount(0, { timeout: 8000 });
  await expect(page.getByTestId("cashflow")).not.toHaveAttribute("data-provisional", "true");
  expect(await text(page, "cashflow-out")).toMatch(/1,652\.29/);
  await expect(page.getByTestId("cashflow-updating-live")).toBeEmpty();
});

for (const scheme of ["light", "dark"] as const) {
  for (const locale of ["en", "pt-BR"] as const) {
    test(`the updating state passes the WCAG AA checks, with the figures and the plot at full strength, in ${locale} and the ${scheme} theme`, async ({ page }) => {
      await page.emulateMedia({ colorScheme: scheme, reducedMotion: "reduce" });
      await openAccount(page, rows, locale, { accountsDelayMs: 9000 }, "[data-testid=cashflow-updating]");
      await expect(page.getByTestId("cashflow")).toHaveAttribute("data-provisional", "true");
      expect(await violations(page)).toEqual([]);
      const strength = await page.evaluate(() => {
        const o = (sel: string) => Number(getComputedStyle(document.querySelector(sel)!).opacity);
        return { fig: o(".cf-kpi-fig"), ylab: o(".cf-ylab"), bubble: o(".cf-bubble"), svg: o(".cf-plot > svg") };
      });
      expect(strength.fig).toBe(1);
      expect(strength.ylab).toBe(1);
      expect(strength.bubble).toBe(1);
      expect(strength.svg).toBeGreaterThanOrEqual(0.8);
    });
  }
}

test("a failed list of own accounts keeps the numbers, adds a short inline notice that says what may be off, and retry fixes it", async ({ page }) => {
  const failing: Options = { accountsStatus: 500 };
  await openAccount(page, rows, "en", failing, "[data-testid=cashflow-own-failed]");
  const notice = page.getByTestId("cashflow-own-failed");
  await expect(notice).toContainText("transfers between your own accounts may be counted as money in or out");
  const box = (await notice.boundingBox())!;
  expect(box.height).toBeLessThan(90);
  const textWidth = await notice.locator(".inline-notice-text").evaluate((el) => el.getBoundingClientRect().width);
  expect(textWidth).toBeLessThan(640);
  await expect(page.getByTestId("cashflow-out")).toBeVisible();
  expect(await text(page, "cashflow-out")).toMatch(/1,952\.29/);
  expect(await violations(page)).toEqual([]);
  failing.accountsStatus = undefined;
  await notice.getByRole("button", { name: "Try again" }).click();
  await expect(page.getByTestId("cashflow-own-failed")).toHaveCount(0);
  expect(await text(page, "cashflow-out")).toMatch(/1,652\.29/);
});

test("the loading state mirrors the screen and does not jump when the data arrives, and the shimmer stops with reduced motion", async ({ page }) => {
  for (const size of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(size);
    await page.emulateMedia({ reducedMotion: "no-preference" });
    await openAccount(page, rows, "en", { statementDelayMs: 2500 }, "[data-testid=account-skeleton]");
    const skeleton = await page.evaluate(() => {
      const top = (sel: string) => document.querySelector(sel)?.getBoundingClientRect().top;
      const root = document.querySelector("[data-testid=account-skeleton]")!;
      const blocks = [...root.querySelectorAll(".skeleton")].map((e) => e.getBoundingClientRect());
      return {
        title: document.querySelector("h1")?.textContent,
        balance: blocks.find((b) => b.height === 56)?.top,
        kpis: top(".cf-skeleton .cf-kpis"),
        toolbar: top(".cf-skeleton .cf-toolbar"),
        plot: top(".cf-skeleton-plot"),
        plotHeight: document.querySelector(".cf-skeleton-plot")?.getBoundingClientRect().height,
        rows: root.querySelectorAll(".skeleton-row").length,
        statusCount: document.querySelectorAll("[role=status]").length,
        overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        scrollY: window.scrollY,
      };
    });
    expect(skeleton.title).toBe("Your balance");
    expect(skeleton.rows).toBe(4);
    expect(skeleton.statusCount).toBe(1);
    expect(skeleton.overflow).toBeLessThanOrEqual(0);
    const animated = await page.locator(".skeleton").first().evaluate((el) => getComputedStyle(el).animationName);
    expect(animated).toBe("shimmer");
    await page.emulateMedia({ reducedMotion: "reduce" });
    const duration = await page.locator(".skeleton").first().evaluate((el) => parseFloat(getComputedStyle(el).animationDuration));
    expect(duration).toBeLessThan(0.01);
    await expect(page.getByTestId("cashflow")).toBeVisible({ timeout: 10_000 });
    await page.waitForTimeout(400);
    const real = await page.evaluate(() => {
      const top = (sel: string) => document.querySelector(sel)?.getBoundingClientRect().top;
      return { balance: top("[data-testid=balance]"), kpis: top(".cf-kpis"), toolbar: top(".cf-toolbar"), plot: top(".cf-plot"), plotHeight: document.querySelector(".cf-plot")?.getBoundingClientRect().height };
    });
    expect(Math.abs(real.balance! - skeleton.balance!), JSON.stringify({ skeleton, real })).toBeLessThanOrEqual(8);
    expect(Math.abs(real.kpis! - skeleton.kpis!), JSON.stringify({ skeleton, real })).toBeLessThanOrEqual(6);
    expect(Math.abs(real.toolbar! - skeleton.toolbar!), JSON.stringify({ skeleton, real })).toBeLessThanOrEqual(6);
    expect(Math.abs(real.plot! - skeleton.plot!), JSON.stringify({ skeleton, real })).toBeLessThanOrEqual(6);
    expect(Math.abs(real.plotHeight! - skeleton.plotHeight!), JSON.stringify({ skeleton, real })).toBeLessThanOrEqual(12);
    await page.unrouteAll({ behavior: "ignoreErrors" });
  }
});

test("the top of the page is tight: one window for the numbers, no second 30-day strip, Flow and Ledger lead and Week and Month sit with the chart", async ({ page }) => {
  for (const size of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(size);
    await openAccount(page);
    await expect(page.getByText(/Money in, 30 days/)).toHaveCount(0);
    const m = await page.evaluate(() => {
      const rect = (sel: string) => document.querySelector(sel)!.getBoundingClientRect();
      const px = (sel: string) => parseFloat(getComputedStyle(document.querySelector(sel)!).fontSize);
      const meta = rect(".hero-meta");
      const side = document.querySelector(".hero-side");
      const hero = rect(".hero");
      const sec = rect(".sec");
      const title = rect(".sec-title");
      const win = rect("[data-testid=cashflow-window]");
      const view = rect(".sec-head .seg");
      const period = rect(".cf-toolbar .seg");
      const plot = rect(".cf-plot");
      const heroBottom = Math.max(meta.bottom, side ? side.getBoundingClientRect().bottom : 0);
      return {
        gapToDivider: sec.top - heroBottom,
        heroToFirstNumber: rect("[data-testid=cashflow-in]").top - hero.bottom,
        titleToWindow: win.top - title.bottom,
        periodToPlot: plot.top - period.bottom,
        periodInHead: document.querySelectorAll(".sec-head .seg").length,
        viewSegHeight: view.height,
        periodSegHeight: period.height,
        balanceFont: px("[data-testid=balance]"),
        inFont: px("[data-testid=cashflow-in]"),
        outFont: px("[data-testid=cashflow-out]"),
        netFont: px("[data-testid=cashflow-net]"),
        netLabel: document.querySelector("[data-kind=net] .cf-kpi-label")!.textContent,
        transferTop: rect(".hero-side .btn").top - meta.bottom,
        stacked: document.querySelectorAll(".cf-head .seg").length,
      };
    });
    console.log(size.width, JSON.stringify(m));
    expect(m.gapToDivider).toBeLessThanOrEqual(64);
    expect(m.periodInHead).toBe(1);
    expect(m.stacked).toBe(0);
    expect(m.periodToPlot).toBeLessThanOrEqual(60);
    expect(m.titleToWindow).toBeLessThanOrEqual(44);
    expect(m.balanceFont).toBeGreaterThan(m.netFont * 1.4);
    expect(m.netFont).toBeLessThanOrEqual(28);
    expect(m.inFont).toBeLessThanOrEqual(m.netFont);
    expect(m.netLabel).toMatch(/Net over \d+ days/);
    if (size.width < 900) expect(m.transferTop).toBeGreaterThanOrEqual(12);
    await page.unrouteAll({ behavior: "ignoreErrors" });
  }
});

const longRows: Row[] = [{ ago: 94, amount: 3000, kind: "deposit", reference: "Transfer from Bank" }];
for (let w = 13; w >= 0; w--) {
  longRows.push({ ago: w * 7 + 3, amount: 1500 + ((w * 377) % 900), kind: "deposit", reference: "Salary" });
  longRows.push({ ago: w * 7 + 1, amount: -(900 + ((w * 211) % 1100)), kind: "card-purchase", merchant: "Market" });
}

interface AxisLabel {
  text: string;
  col: number;
  left: number;
  right: number;
  bold: boolean;
  astLeft: number | null;
  digitsRight: number | null;
}

const axisLabels = (page: Page): Promise<{ labels: AxisLabel[]; cols: number }> =>
  page.evaluate(() => {
    const cols = [...document.querySelectorAll("[data-testid^=cashflow-col-]")].map((e) => {
      const b = e.getBoundingClientRect();
      return b.left + b.width / 2;
    });
    const labels = [...document.querySelectorAll(".cf-xlab:not(.cf-xmonth)")].map((e) => {
      const b = e.getBoundingClientRect();
      const mid = (b.left + b.right) / 2;
      const col = cols.reduce((best, x, i) => (Math.abs(x - mid) < Math.abs(cols[best]! - mid) ? i : best), 0);
      const ast = e.querySelector(".cf-ast");
      const range = document.createRange();
      range.selectNodeContents(e.firstChild!);
      return { text: (e.textContent ?? "").trim(), col, left: b.left, right: b.right, bold: Number(getComputedStyle(e).fontWeight) >= 600, astLeft: ast ? ast.getBoundingClientRect().left : null, digitsRight: ast ? range.getBoundingClientRect().right : null };
    });
    return { labels, cols: cols.length };
  });

for (const [width, locale] of [[390, "en"], [390, "pt-BR"], [360, "en"], [360, "pt-BR"], [320, "en"], [320, "pt-BR"]] as const) {
  test(`nine weeks at ${width}px in ${locale}: the first and the last week keep a label, labels never touch and the asterisk hugs its number`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 });
    await openAccount(page, rows, locale);
    const { labels, cols } = await axisLabels(page);
    expect(cols).toBe(9);
    const at = new Set(labels.map((l) => l.col));
    expect(at.has(0), JSON.stringify(labels)).toBe(true);
    expect(at.has(cols - 1), JSON.stringify(labels)).toBe(true);
    expect(labels.length, JSON.stringify(labels)).toBe(cols);
    const sorted = [...labels].sort((a, b) => a.left - b.left);
    for (let i = 1; i < sorted.length; i++) expect(sorted[i]!.left - sorted[i - 1]!.right, JSON.stringify(sorted)).toBeGreaterThanOrEqual(3);
    for (const l of labels) if (l.astLeft !== null) expect(l.astLeft - l.digitsRight!, JSON.stringify(l)).toBeLessThanOrEqual(3);
  });
}

for (const [width, locale] of [[390, "en"], [360, "pt-BR"], [320, "en"]] as const) {
  test(`thirteen weeks at ${width}px in ${locale}: labels follow a regular step anchored on the last week, which is always labelled`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 });
    await openAccount(page, longRows, locale);
    const { labels, cols } = await axisLabels(page);
    expect(cols).toBe(13);
    const picked = labels.map((l) => l.col).sort((a, b) => a - b);
    expect(picked[picked.length - 1], JSON.stringify(labels)).toBe(12);
    expect(picked[0], JSON.stringify(labels)).toBe(0);
    const selected = labels.find((l) => l.bold)!.col;
    const others = picked.filter((c) => c !== selected);
    const step = Math.min(...others.slice(1).map((c, i) => c - others[i]!));
    const anchors = [];
    for (let c = 12; c >= 0; c -= step) anchors.push(c);
    for (const c of anchors) if (Math.abs(c - selected) > 1) expect(picked, JSON.stringify({ picked, step, selected })).toContain(c);
    for (const c of picked) if (c !== selected) expect(anchors, JSON.stringify({ picked, step, selected })).toContain(c);
    const sorted = [...labels].sort((a, b) => a.left - b.left);
    for (let i = 1; i < sorted.length; i++) expect(sorted[i]!.left - sorted[i - 1]!.right, JSON.stringify(sorted)).toBeGreaterThanOrEqual(3);
  });
}

for (const [locale, currency, suffix] of [["en", "USD", "K"], ["en", "GBP", "K"], ["pt-BR", "BRL", "mil"]] as const) {
  test(`the axis writes ${currency} in ${locale} with the same small raised symbol as every other amount and one suffix case`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await openAccount(page, rows, locale, { currency });
    const ticks = await page.evaluate(() =>
      [...document.querySelectorAll(".cf-ylab:not(.cf-striplab)")].map((e) => {
        const cu = e.querySelector(".cu")!;
        const cb = cu.getBoundingClientRect();
        const numbers = [...e.querySelectorAll(".money-fig")][0]!;
        const gap = Math.min(
          ...[...numbers.childNodes]
            .filter((n) => n.nodeType === 3 && n.textContent?.trim())
            .map((n) => {
              const r = document.createRange();
              r.selectNodeContents(n);
              return Math.abs(r.getBoundingClientRect().left - cb.right);
            }),
        );
        return { text: (e.textContent ?? "").replace(/\s/g, " ").trim(), spaced: cu.getAttribute("data-spaced") === "true", cuSize: parseFloat(getComputedStyle(cu).fontSize), size: parseFloat(getComputedStyle(e).fontSize), raised: getComputedStyle(cu).verticalAlign, gap };
      }),
    );
    expect(ticks.length).toBeGreaterThanOrEqual(3);
    for (const t of ticks) {
      expect(t.cuSize, JSON.stringify(t)).toBeLessThan(t.size);
      expect(t.cuSize, JSON.stringify(t)).toBeGreaterThanOrEqual(11);
      expect(t.raised, JSON.stringify(t)).not.toBe("baseline");
      expect(t.spaced || t.gap >= 1, JSON.stringify(t)).toBe(true);
    }
    const withSuffix = ticks.filter((t) => /[A-Za-z]$/.test(t.text));
    expect(withSuffix.length, JSON.stringify(ticks)).toBeGreaterThan(0);
    for (const t of withSuffix) expect(t.text.endsWith(suffix), JSON.stringify(t)).toBe(true);
  });
}

test("the net strip labels carry the same small raised symbol, and a long row drops labels instead of letting them touch", async ({ page }) => {
  for (const width of [820, 1024, 1440]) {
    await page.setViewportSize({ width, height: 900 });
    await openAccount(page, longRows, "pt-BR", { currency: "BRL" });
    const m = await page.evaluate(() => {
      const labs = [...document.querySelectorAll(".cf-netlab")].map((e) => { const b = e.getBoundingClientRect(); return { left: b.left, right: b.right, cu: e.querySelectorAll(".cu").length, text: e.textContent }; });
      return labs.sort((a, b) => a.left - b.left);
    });
    expect(m.length).toBeGreaterThan(3);
    for (const l of m) expect(l.cu, JSON.stringify(l)).toBe(1);
    for (let i = 1; i < m.length; i++) expect(m[i]!.left - m[i - 1]!.right, `${width} ${JSON.stringify(m)}`).toBeGreaterThanOrEqual(4);
    await expect(page.locator(".cf-netlab[data-selected=true]")).toHaveCount(1);
  }
});

test("a touch that starts a vertical scroll does not change the week, a tap (even with a slight slip) does, and a horizontal drag moves it", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await openAccount(page);
  const chart = page.getByTestId("cashflow-chart");
  const start = await spoken(page);
  const box = (await page.getByTestId("cashflow-col-1").boundingBox())!;
  const other = (await page.getByTestId("cashflow-col-5").boundingBox())!;
  const fire = (type: string, x: number, y: number) =>
    chart.evaluate((el, a) => el.dispatchEvent(new PointerEvent(a.type, { pointerType: "touch", pointerId: 7, clientX: a.x, clientY: a.y, bubbles: true, buttons: a.type === "pointerup" ? 0 : 1 })), { type, x, y });
  await fire("pointerdown", other.x + other.width / 2, box.y + 60);
  expect(await spoken(page)).toBe(start);
  await fire("pointermove", other.x + other.width / 2 + 2, box.y + 100);
  await fire("pointermove", other.x + other.width / 2 + 3, box.y + 160);
  await chart.evaluate((el) => el.dispatchEvent(new PointerEvent("pointercancel", { pointerType: "touch", pointerId: 7, bubbles: true })));
  expect(await spoken(page)).toBe(start);
  await fire("pointerdown", other.x + other.width / 2, box.y + 60);
  await fire("pointerup", other.x + other.width / 2, box.y + 60);
  const tapped = await spoken(page);
  expect(tapped).not.toBe(start);
  await fire("pointerdown", box.x + box.width / 2, box.y + 60);
  await fire("pointermove", box.x + box.width / 2 + 1, box.y + 61);
  await fire("pointermove", box.x + box.width / 2 + 2, box.y + 61);
  await fire("pointerup", box.x + box.width / 2 + 2, box.y + 61);
  const slipped = await spoken(page);
  expect(slipped).toContain("Oct 19 to 25");
  expect(slipped).not.toBe(tapped);
  await fire("pointerdown", other.x + other.width / 2, box.y + 60);
  await fire("pointermove", other.x + other.width / 2 - box.width * 2, box.y + 62);
  expect(await spoken(page)).not.toBe(slipped);
  expect(await spoken(page)).not.toBe(tapped);
  await fire("pointerup", other.x + other.width / 2 - box.width * 2, box.y + 62);
});

test("forced colors: the pressed Flow, Ledger, Week and Month buttons stay distinguishable and the tooltip and notices keep an edge", async ({ page }) => {
  await page.emulateMedia({ forcedColors: "active" });
  await openAccount(page, rows, "en", { accountsStatus: 500 }, "[data-testid=cashflow-own-failed]");
  const look = await page.evaluate(() => {
    const group = (label: string) => [...document.querySelectorAll(`[role=group][aria-label="${label}"] .seg-item`)].map((b) => ({ pressed: b.getAttribute("aria-pressed"), bg: getComputedStyle(b).backgroundColor, color: getComputedStyle(b).color }));
    const edge = (sel: string) => { const s = getComputedStyle(document.querySelector(sel)!); return `${s.borderTopWidth} ${s.borderTopStyle}`; };
    return { view: group("Chart view"), period: group("Group by"), bubble: edge(".cf-bubble"), notice: edge(".inline-notice"), kpis: getComputedStyle(document.querySelector(".cf-kpis")!).borderBottomWidth };
  });
  for (const set of [look.view, look.period]) {
    expect(set.length, JSON.stringify(look)).toBe(2);
    const on = set.find((b) => b.pressed === "true")!;
    const off = set.find((b) => b.pressed === "false")!;
    expect(`${on.bg}|${on.color}`, JSON.stringify(look)).not.toBe(`${off.bg}|${off.color}`);
  }
  expect(look.bubble).toBe("1px solid");
  expect(look.notice).toBe("1px solid");
  expect(look.kpis).toBe("1px");
});

test("the warning about a failed list of accounts is an alert, so it is spoken when it appears", async ({ page }) => {
  await openAccount(page, rows, "en", { accountsStatus: 500 }, "[data-testid=cashflow-own-failed]");
  await expect(page.getByTestId("cashflow-own-failed")).toHaveAttribute("role", "alert");
  await expect(page.getByRole("alert").filter({ hasText: "may be counted as money in or out" })).toBeVisible();
});

test("the page has no two landmarks with the same role and no name", async ({ page }) => {
  await openAccount(page);
  const result = await new AxeBuilder({ page }).withRules(["landmark-unique", "landmark-complementary-is-top-level", "landmark-no-duplicate-banner", "region"]).analyze();
  expect(result.violations.filter((v) => v.id === "landmark-unique").map((v) => v.nodes.map((n) => n.target.join(" ")))).toEqual([]);
  await expect(page.locator("aside.side")).toHaveAttribute("aria-label", "Sidebar");
  await expect(page.locator("aside.col-aside")).toHaveAttribute("aria-label", "New operation");
});

test("the Transfer button stays in the hero's top row down to 820px, aligned with the New operation column on desktop and on the right edge when the page is one column, and drops below the balance only on a phone", async ({ page }) => {
  const place = () =>
    page.evaluate(() => {
      const hero = document.querySelector(".hero")!.getBoundingClientRect();
      const btn = document.querySelector(".hero-side .btn")!.getBoundingClientRect();
      const bal = document.querySelector("[data-testid=balance]")!.getBoundingClientRect();
      const aside = document.querySelector("aside.col-aside")?.getBoundingClientRect();
      return { heroRight: hero.right, btnRight: btn.right, btnLeft: btn.left, balRight: bal.right, btnTop: btn.top, balBottom: bal.bottom, asideLeft: aside?.left ?? null };
    });
  await page.setViewportSize({ width: 1440, height: 900 });
  await openAccount(page);
  const wide = await place();
  expect(Math.abs(wide.btnLeft - wide.asideLeft!), JSON.stringify(wide)).toBeLessThanOrEqual(1);
  for (const width of [1024, 820]) {
    await page.setViewportSize({ width, height: 900 });
    await openAccount(page);
    const p = await place();
    expect(Math.abs(p.heroRight - p.btnRight), `${width} ${JSON.stringify(p)}`).toBeLessThanOrEqual(1);
    expect(p.btnLeft, `${width} ${JSON.stringify(p)}`).toBeGreaterThan(p.balRight);
    expect(p.btnTop, `${width} ${JSON.stringify(p)}`).toBeLessThan(p.balBottom);
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await openAccount(page);
  const phone = await place();
  expect(phone.btnTop).toBeGreaterThan(phone.balBottom);
});

test("ledger view at 320px still gives three dates on its axis", async ({ page }) => {
  for (const width of [320, 390, 1440]) {
    await page.setViewportSize({ width, height: 800 });
    await openAccount(page);
    await page.getByRole("button", { name: "Ledger", exact: true }).click();
    await expect(page.getByTestId("balance-chart")).toBeVisible();
    const dates = await page.evaluate(() => [...document.querySelectorAll("[data-testid=balance-chart] text.chart-tick")].map((t) => t.textContent ?? "").filter((t) => /^[A-Z][a-z]{2} \d+$/.test(t)));
    expect(dates.length, `${width}: ${dates.join(", ")}`).toBeGreaterThanOrEqual(3);
  }
});

for (const [width, scheme, locale] of [[1024, "dark", "pt-BR"], [1440, "light", "en"], [390, "light", "en"]] as const) {
  test(`ledger view at ${width}px in ${locale}, ${scheme}: clusters of movements never touch, even when a late member of one sits next to the start of the next`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.emulateMedia({ colorScheme: scheme });
    const dense: Row[] = [{ ago: 29, amount: 2000, kind: "deposit", reference: "Transfer from Bank" }];
    let ago = 28.5;
    for (let k = 0; ago > 0.3; k++) {
      dense.push({ ago, amount: (k % 3 === 0 ? -1 : 1) * (20 + ((k * 37) % 90)), kind: k % 3 === 0 ? "withdrawal" : "deposit", reference: k % 3 === 0 ? undefined : "Gift" });
      ago -= 0.07 + ((k * 7919) % 100) / 100 * 0.45;
    }
    await openAccount(page, dense, locale);
    await page.getByRole("button", { name: locale === "en" ? "Ledger" : "Razão", exact: true }).click();
    await expect(page.getByTestId("balance-chart")).toBeVisible();
    await page.waitForTimeout(400);
    const marks = await page.evaluate(() =>
      [...document.querySelectorAll("[data-testid=balance-chart] .chart-cluster .chart-mark")].map((e) => ({ x: Number(e.getAttribute("cx") ?? Number(e.getAttribute("x")) + 14), y: Number(e.getAttribute("cy") ?? Number(e.getAttribute("y")) + 7), r: Number(e.getAttribute("r") ?? 14) })),
    );
    expect(marks.length).toBeGreaterThan(5);
    for (let i = 1; i < marks.length; i++) {
      const d = Math.hypot(marks[i]!.x - marks[i - 1]!.x, marks[i]!.y - marks[i - 1]!.y);
      expect(d, `${width}: ${JSON.stringify(marks.slice(i - 1, i + 1))}`).toBeGreaterThanOrEqual(marks[i]!.r + marks[i - 1]!.r + 1);
    }
  });
}
