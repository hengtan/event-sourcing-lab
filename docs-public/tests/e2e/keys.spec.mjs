import { test, expect } from "@playwright/test";

const slug = ["what-this-is", "system-at-a-glance", "the-money-path", "a-transfer-that-fails", "tenants-and-the-bank-port", "reliability", "security", "ai-assisted-engineering", "scope-and-limits"];
const step = (n, loc = "en") => `/docs/${loc}/tour/${n}-${slug[n - 1]}/`;

test("arrow keys and J/K move between tour steps, and stop at the ends", async ({ page }) => {
  await page.goto(step(3));
  await expect(page.locator(".rail-steps a[aria-current=step]")).toHaveAttribute("aria-label", /Step 3/);
  await page.keyboard.press("ArrowRight");
  await expect(page).toHaveURL(step(4));
  await page.keyboard.press("j");
  await expect(page).toHaveURL(step(5));
  await page.keyboard.press("k");
  await expect(page).toHaveURL(step(4));
  await page.keyboard.press("ArrowLeft");
  await expect(page).toHaveURL(step(3));
  await page.goto(step(1));
  await page.keyboard.press("ArrowLeft");
  await expect(page).toHaveURL(step(1));
  await page.goto(step(9));
  await page.keyboard.press("ArrowRight");
  await expect(page).toHaveURL(step(9));
});

test("the progress rail shows the step and links to every step", async ({ page }) => {
  await page.goto(step(6));
  await expect(page.locator(".rail-label")).toContainText("Step 6 of 9");
  await expect(page.locator(".rail-steps a")).toHaveCount(9);
  await page.locator(".rail-steps a").nth(1).focus();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(step(2));
});

test("keys do nothing while typing, and the rail stays in view", async ({ page }) => {
  await page.goto(step(3));
  await page.keyboard.press("Control+k");
  await expect(page.locator("#search")).toHaveAttribute("open", "");
  await page.keyboard.type("jjk");
  await expect(page).toHaveURL(step(3));
  await page.keyboard.press("Escape");
  await expect(page.locator("#search")).not.toHaveAttribute("open", "");
  await page.mouse.wheel(0, 900);
  await page.waitForTimeout(200);
  await expect(page.locator(".rail")).toBeInViewport();
});

test("Portuguese steps use the same keys", async ({ page }) => {
  await page.goto(step(2, "pt"));
  await page.keyboard.press("ArrowRight");
  await expect(page).toHaveURL(step(3, "pt"));
  await expect(page.locator(".rail-label")).toContainText("Passo 3 de 9");
});

test("search finds guides, decisions and operations, in both languages", async ({ page }) => {
  await page.goto("/docs/en/");
  await page.keyboard.press("Control+k");
  await expect(page.locator(".s-group").first()).toHaveText("Recommended");
  await page.keyboard.type("saga");
  await expect(page.locator(".s-item").first()).toBeVisible();
  await page.fill("#search-input", "deposits");
  await expect(page.locator(".s-group", { hasText: "Operations" })).toBeVisible();
  await page.fill("#search-input", "signature");
  await expect(page.locator(".s-group", { hasText: "Failures" })).toBeVisible();
  await page.fill("#search-input", "outbox");
  await expect(page.locator(".s-group", { hasText: "Decisions" })).toBeVisible();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/\/docs\/en\/(decisions|tour|architecture)\//);
  await page.goto("/docs/pt/");
  await page.keyboard.press("Control+k");
  await page.keyboard.type("transferência");
  await expect(page.locator(".s-item").first()).toBeVisible();
});

test("the language is remembered and the root page follows it", async ({ page }) => {
  await page.goto("/docs/en/tour/4-a-transfer-that-fails/");
  await page.locator("a.lang").click();
  await expect(page).toHaveURL("/docs/pt/tour/4-a-transfer-that-fails/");
  await page.goto("/docs/");
  await expect(page).toHaveURL("/docs/pt/");
});

test("the theme choice is remembered", async ({ page }) => {
  await page.goto("/docs/en/");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.locator("[data-theme-toggle]").click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
  await page.goto("/docs/en/decisions/");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
});

test("the mobile drawer opens and closes with the keyboard and the scrim", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(step(5));
  await expect(page.locator("#sidebar")).toBeHidden();
  await page.locator("[data-drawer]").click();
  await expect(page.locator("#sidebar")).toBeVisible();
  await page.locator("[data-scrim]").click({ position: { x: 380, y: 400 } });
  await expect(page.locator("#sidebar")).toBeHidden();
});

test("the live demo link stays in the header on a phone, and no control is squeezed or pushed off screen", async ({ page }) => {
  const pages = [["en/", "Live demo"], ["pt/", "Demo ao vivo"], ["en/tour/3-the-money-path/", "Live demo"], ["pt/architecture/ledger/", "Demo ao vivo"], ["en/reference/", "Live demo"]];
  for (const width of [390, 360, 320]) {
    await page.setViewportSize({ width, height: 844 });
    for (const [path, name] of pages) {
      const where = `${path} at ${width} px`;
      await page.goto(`/docs/${path}`);
      const demo = page.locator("header.top").getByRole("link", { name, exact: true });
      await expect(demo, where).toBeVisible();
      await expect(demo, where).toHaveAttribute("href", "https://lab.mocktstudio.com");
      await expect(demo, where).toBeInViewport({ ratio: 1 });
      await expect(page.locator("header.top a.brand"), where).toHaveAccessibleName("Event Sourcing Lab");
      const header = await page.evaluate(() => {
        const controls = [...document.querySelectorAll(".top-in .burger, .top-in .brand, .top-in .search-btn, .top-in .top-demo, .top-in [data-theme-toggle], .top-in .lang")]
          .map((el) => ({ el, box: el.getBoundingClientRect() }))
          .filter(({ el, box }) => getComputedStyle(el).display !== "none" && box.width > 0)
          .map(({ el, box }) => ({ name: el.className || el.tagName, min: el.matches(".brand") ? 24 : 36, left: Math.round(box.left), right: Math.round(box.right), width: Math.round(box.width), height: Math.round(box.height) }))
          .sort((a, b) => a.left - b.left);
        return { controls, viewport: document.documentElement.clientWidth, overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth };
      });
      expect(header.overflow, `horizontal overflow on ${where}`).toBeLessThanOrEqual(0);
      expect(header.controls.filter((c) => c.width < c.min || c.height < c.min), `squeezed header controls on ${where}`).toEqual([]);
      expect(header.controls.filter((c, i) => c.left < 0 || c.right > header.viewport || (i > 0 && c.left < header.controls[i - 1].right)), `header controls that overlap or leave the screen on ${where}`).toEqual([]);
    }
  }
});

test("diagram buttons open a full size view and copy blocks work", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  await page.goto(step(4));
  await page.locator("[data-fig-open]").first().click();
  await expect(page.locator("dialog.fig-dialog[open] svg")).toBeVisible();
  await page.keyboard.press("Escape");
  await page.goto("/docs/en/architecture/accounts/guide/");
  await page.locator("[data-copy]").first().click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toContain("POST /api/accounts/accounts");
});

test("the helpful row stores and sends nothing", async ({ page }) => {
  const requests = [];
  page.on("request", (r) => { if (r.method() !== "GET") requests.push(r.url()); });
  await page.goto("/docs/en/decisions/");
  await page.locator("[data-yes]").click();
  await expect(page.locator(".helpful-thanks")).toBeVisible();
  expect(requests).toEqual([]);
  expect(await page.evaluate(() => Object.keys(localStorage).filter((k) => !k.startsWith("ls_docs_")))).toEqual([]);
});

test("no request leaves the origin on any kind of page", async ({ page, baseURL }) => {
  const foreign = [];
  page.on("request", (r) => { const u = new URL(r.url()); if (!/^(data|blob):/.test(r.url()) && u.origin !== baseURL) foreign.push(r.url()); });
  for (const path of ["en/", "en/tour/1-what-this-is/", "pt/architecture/bff/", "en/decisions/", "en/updates/", "en/reference/"]) {
    await page.goto(`/docs/${path}`);
    await page.waitForLoadState("networkidle");
  }
  expect(foreign).toEqual([]);
});
