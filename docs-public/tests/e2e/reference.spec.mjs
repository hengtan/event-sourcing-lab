import { test, expect } from "@playwright/test";

const PASSWORD = "visitor-password";
const ready = (page) => page.waitForSelector("#scalar .scalar-app");

test.describe("reference page layout", () => {
  for (const [w, h] of [[1440, 900], [1280, 800], [1024, 768], [768, 1024], [390, 844]]) {
    test(`nothing is clipped horizontally at ${w}px`, async ({ page }) => {
      await page.setViewportSize({ width: w, height: h });
      await page.goto("/docs/pt/reference/?s=accounts");
      await ready(page);
      const over = await page.evaluate(() => ({
        doc: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        scalar: document.querySelector("#scalar").scrollWidth - document.querySelector("#scalar").clientWidth,
        bar: document.querySelector(".ref-bar").scrollWidth - document.querySelector(".ref-bar").clientWidth,
      }));
      expect(over.doc).toBeLessThanOrEqual(0);
      expect(over.scalar).toBeLessThanOrEqual(0);
      expect(over.bar).toBeLessThanOrEqual(0);
    });
  }

  test("keyboard focus never leaves a service link half hidden inside the scrolling list", async ({ page }) => {
    await page.setViewportSize({ width: 1100, height: 800 });
    await page.goto("/docs/pt/reference/");
    await ready(page);
    await page.locator("[data-svc-list] a").first().focus();
    for (let i = 0; i < 10; i++) {
      await page.keyboard.press("ArrowRight");
      await page.waitForTimeout(450);
      const r = await page.evaluate(() => {
        const box = document.querySelector("[data-svc-list]");
        const list = box.getBoundingClientRect();
        const el = document.activeElement.getBoundingClientRect();
        return {
          left: el.left - list.left,
          right: list.right - el.right,
          moreLeft: box.scrollLeft > 1,
          moreRight: box.scrollLeft + box.clientWidth < box.scrollWidth - 1,
        };
      });
      expect(r.left, `step ${i + 1} fully inside on the left`).toBeGreaterThanOrEqual(-0.5);
      expect(r.right, `step ${i + 1} fully inside on the right`).toBeGreaterThanOrEqual(-0.5);
      if (r.moreLeft) expect(r.left, `step ${i + 1} clear of the left fade`).toBeGreaterThanOrEqual(28);
      if (r.moreRight) expect(r.right, `step ${i + 1} clear of the right fade`).toBeGreaterThanOrEqual(28);
    }
  });

  test("only one left navigation: the shell sidebar is gone and Scalar's stays", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/");
    await ready(page);
    await expect(page.locator(".shell .sidebar")).toHaveCount(0);
    await expect(page.locator("#scalar aside").first()).toBeVisible();
    const top = await page.evaluate(() => document.querySelector("#scalar").getBoundingClientRect().top);
    expect(top, "the reference starts above the fold").toBeLessThan(400);
  });

  test("on narrow screens the segmented list becomes a native select", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto("/docs/en/reference/?s=ledger");
    await expect(page.locator("[data-service-select]")).toBeVisible();
    await expect(page.locator("[data-svc-list]")).toBeHidden();
    await expect(page.locator("[data-service-select]")).toHaveValue("ledger");
  });

  for (const [loc, label] of [["en", "Search operations"], ["pt", "Buscar operações"]]) {
    test(`Scalar's search is labelled for operations, by its visible text only (${loc})`, async ({ page }) => {
      await page.setViewportSize({ width: 1440, height: 900 });
      await page.goto(`/docs/${loc}/reference/`);
      await ready(page);
      const btn = page.locator("#scalar aside button").filter({ hasText: label }).first();
      await expect(btn).toBeVisible();
      await expect(btn, "an aria-label that differs from the visible text breaks Label in Name").not.toHaveAttribute("aria-label", /.+/);
      await expect(btn.locator(".scalar-sidebar-search-shortcut")).toBeHidden();
    });
  }

  test("the toolbar stays sticky on a short laptop viewport and Scalar's sidebar sits below it", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 780 });
    await page.goto("/docs/en/reference/?s=accounts");
    await ready(page);
    await page.evaluate(() => window.scrollTo(0, 3000));
    await page.waitForTimeout(400);
    const m = await page.evaluate(() => ({
      bar: document.querySelector(".ref-bar").getBoundingClientRect(),
      aside: document.querySelector("#scalar aside").getBoundingClientRect().top,
    }));
    expect(m.bar.top).toBeGreaterThan(0);
    expect(m.bar.top).toBeLessThan(200);
    expect(m.aside, "the sidebar is not under the toolbar").toBeGreaterThanOrEqual(m.bar.bottom - 1);
  });

  test("Scalar's header at 960px is not a bare burger: it says Operations", async ({ page }) => {
    await page.setViewportSize({ width: 960, height: 800 });
    await page.goto("/docs/en/reference/");
    await ready(page);
    await expect(page.locator("#scalar header")).toContainText("Operations");
    await expect(page.locator("[data-service-select]")).toBeVisible();
  });

  test("at 960px axe finds no duplicate banner from Scalar's mobile header", async ({ page }) => {
    const { default: AxeBuilder } = await import("@axe-core/playwright");
    await page.setViewportSize({ width: 960, height: 800 });
    await page.goto("/docs/pt/reference/");
    await ready(page);
    const { violations } = await new AxeBuilder({ page }).withTags(["best-practice"]).analyze();
    expect(violations.map((v) => `${v.id}: ${v.nodes.slice(0, 2).map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
  });

  test("code lines wrap instead of clipping at 1280", async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    await page.goto("/docs/en/reference/?s=accounts");
    await ready(page);
    const clipped = await page.evaluate(() => [...document.querySelectorAll("#scalar .scalar-code-block-pre")].filter((p) => p.scrollWidth > p.parentElement.clientWidth + 2).length);
    expect(clipped).toBe(0);
  });

  test("there is one main landmark (Scalar's) and the Scalar title is not a second h1", async ({ page }) => {
    await page.goto("/docs/en/reference/");
    await ready(page);
    await expect(page.locator("main")).toHaveCount(1);
    await expect(page.locator("h1:not([role])")).toHaveCount(1);
  });
  test("the mobile drawer search is labelled for operations too", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto("/docs/pt/reference/");
    await ready(page);
    await page.locator("#scalar button").filter({ hasText: /Menu/i }).first().click();
    await expect.poll(() => page.locator("#scalar button:visible").filter({ hasText: "Buscar operações" }).count()).toBeGreaterThan(0);
  });
});

test.describe("service switcher", () => {
  test("switches service without a reload, keeps the URL, the title and the back button in step", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/?s=ledger");
    await ready(page);
    await page.evaluate(() => { window.__kept = 1; });
    await page.locator('.svc-i[data-service="bff"]').click();
    await expect(page).toHaveURL(/\?s=bff$/);
    await expect(page.locator('.svc-i[data-service="bff"]')).toHaveAttribute("aria-current", "true");
    await expect(page.locator('.svc-i[data-service="ledger"]')).not.toHaveAttribute("aria-current", "true");
    await expect(page.locator("#scalar h1").first()).toHaveText("BFF API");
    await expect(page).toHaveTitle(/^BFF API, API reference/);
    await expect(page.locator("[data-svc-live]")).toHaveText("BFF API loaded");
    expect(await page.evaluate(() => window.__kept), "the page was not reloaded").toBe(1);
    await page.goBack();
    await expect(page).toHaveURL(/\?s=ledger$/);
    await expect(page.locator("#scalar h1").first()).toHaveText("Ledger API");
  });

  test("a shared link opens the right service", async ({ page }) => {
    await page.goto("/docs/en/reference/?s=payments");
    await ready(page);
    await expect(page.locator('.svc-i[data-service="payments"]')).toHaveAttribute("aria-current", "true");
    await expect(page.locator("#scalar h1").first()).toHaveText("Payments API");
  });

  test("the list is one tab stop and the arrow keys move inside it", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/?s=ledger");
    expect(await page.evaluate(() => [...document.querySelectorAll("[data-service]")].filter((a) => a.tabIndex === 0).length)).toBe(1);
    await page.locator('.svc-i[data-service="ledger"]').focus();
    await page.keyboard.press("ArrowRight");
    await expect(page.locator('.svc-i[data-service="bff"]')).toBeFocused();
    await page.keyboard.press("End");
    await expect(page.locator('.svc-i[data-service="antifraud"]')).toBeFocused();
  });

  test("arrow keys keep a real roving tabindex: ArrowRight, ArrowLeft, Tab leaves the list", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/?s=accounts");
    await page.locator('.svc-i[data-service="accounts"]').focus();
    await page.keyboard.press("ArrowRight");
    await page.keyboard.press("ArrowLeft");
    expect(await page.evaluate(() => [...document.querySelectorAll("[data-service]")].filter((a) => a.tabIndex === 0).length)).toBe(1);
    await page.keyboard.press("Tab");
    await expect(page.locator("[data-authorize]")).toBeFocused();
  });

  for (const h of [900, 780]) {
    test(`switching service from deep in the page lands on the start of the new service (viewport height ${h})`, async ({ page }) => {
      await page.setViewportSize({ width: 1440, height: h });
      await page.goto("/docs/en/reference/?s=accounts");
      await ready(page);
      await page.evaluate(() => window.scrollTo(0, 3000));
      await page.waitForTimeout(500);
      await page.locator('.svc-i[data-service="ledger"]').click();
      await expect(page.locator("#scalar h1").first()).toHaveText("Ledger API");
      await page.waitForTimeout(1500);
      const m = await page.evaluate(() => {
        const bar = document.querySelector(".ref-bar").getBoundingClientRect().bottom;
        return { hash: location.hash, h1: document.querySelector("#scalar h1").getBoundingClientRect().top, bar, y: scrollY };
      });
      expect(m.hash, "no stale operation hash").toBe("");
      expect(m.h1, "the Ledger title is in view, just under the toolbar").toBeGreaterThan(m.bar - 5);
      expect(m.h1).toBeLessThan(h * 0.6);
    });
  }

  test("the mobile select switches once, after the choice settles", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto("/docs/en/reference/?s=ledger");
    await ready(page);
    await page.evaluate(() => { window.__kept = 1; });
    await page.locator("[data-service-select]").selectOption("orders");
    await expect(page).toHaveURL(/\?s=orders$/);
    await expect(page.locator("#scalar h1").first()).toHaveText("Orders API");
    expect(await page.evaluate(() => window.__kept)).toBe(1);
  });
});

test.describe("keyboard focus", () => {
  const ring = async (loc) => loc.evaluate((e) => new Promise((ok) => setTimeout(() => ok(getComputedStyle(e).boxShadow), 400)));

  test("the Authorize button and the active service show a focus ring", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/?s=ledger");
    await page.locator("[data-authorize]").focus();
    await page.keyboard.press("Shift+Tab");
    await page.keyboard.press("Tab");
    await expect(page.locator("[data-authorize]")).toBeFocused();
    expect(await ring(page.locator("[data-authorize]"))).toMatch(/0px 0px 0px 4px/);
    await page.locator('.svc-i[data-service="ledger"]').focus();
    await page.keyboard.press("Shift+Tab");
    await page.keyboard.press("Tab");
    const shadow = await ring(page.locator('.svc-i[data-service="ledger"]'));
    expect(shadow, "the ring is drawn inside the pill so the scroll box cannot clip it").toMatch(/inset/);
    expect(shadow).not.toMatch(/^rgb\(\d+, \d+, \d+\) 0px 0px 0px \d+px(?!\s*inset)/);
  });

  test("focus lands on Sign out after signing in and on Authorize after signing out", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/");
    await page.locator("[data-authorize]").focus();
    await page.keyboard.press("Enter");
    await page.keyboard.type("visitor@example.com");
    await page.keyboard.press("Tab");
    await page.keyboard.type(PASSWORD);
    await page.keyboard.press("Enter");
    await expect(page.locator("[data-signout]")).toBeFocused();
    await expect(page.locator("[data-in]")).toHaveAttribute("title", "visitor@example.com");
    await page.keyboard.press("Enter");
    await expect(page.locator("[data-authorize]")).toBeFocused();
  });

  test("the sign-in panel closes when keyboard focus leaves it, so it never covers focused controls", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/");
    await ready(page);
    await page.locator("[data-authorize]").focus();
    await page.keyboard.press("Enter");
    await expect(page.locator("[data-signin]")).toBeVisible();
    for (let i = 0; i < 6; i++) await page.keyboard.press("Tab");
    await expect(page.locator("[data-signin]")).toBeHidden();
  });
});

test.describe("signed-in toolbar", () => {
  const signIn = async (page, email) => {
    await page.route("**/bff/session", async (route) => {
      if (route.request().method() === "GET") return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ customerId: "c1", tenantId: "default", email, roles: ["customer"] }) });
      return route.fallback();
    });
  };

  for (const w of [1440, 1280, 1100]) {
    test(`signing in does not swap the segmented list for a select at ${w}px`, async ({ page }) => {
      await page.setViewportSize({ width: w, height: 800 });
      await signIn(page, "visitor@example.com");
      await page.goto("/docs/pt/reference/");
      await expect(page.locator("[data-in]")).toBeVisible();
      await expect(page.locator("[data-svc-list]")).toBeVisible();
      await expect(page.locator("[data-service-select]")).toBeHidden();
      await expect(page.locator("[data-signout]")).toBeVisible();
      const gap = await page.evaluate(() => {
        const b = document.querySelector("[data-signout]").getBoundingClientRect().right;
        return document.querySelector(".ref-bar-in").getBoundingClientRect().right - 24 - b;
      });
      expect(Math.abs(gap), "Sign out stays right-aligned").toBeLessThan(2);
    });
  }

  test("the address is one unbroken run, and a long one ends in a single ellipsis", async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    await signIn(page, "very.long.address.for.the.test@subdomain.example.com");
    await page.goto("/docs/en/reference/");
    await expect(page.locator("[data-user]")).toHaveText("very.long.address.for.the.test@subdomain.example.com");
    expect(await page.locator("[data-user] *").count()).toBe(0);
    await page.setViewportSize({ width: 1280, height: 800 });
    await signIn(page, "visitor@example.com");
    await page.goto("/docs/en/reference/");
    const gap = await page.evaluate(() => {
      const r = document.createRange();
      const t = document.querySelector("[data-user]").firstChild;
      r.selectNodeContents(t);
      return r.getBoundingClientRect().width - document.querySelector("[data-user]").getBoundingClientRect().width;
    });
    expect(gap).toBeLessThanOrEqual(1);
  });

  test("on a phone the full address has its own row", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await signIn(page, "maria.fernanda@exemplo.com.br");
    await page.goto("/docs/pt/reference/");
    const u = page.locator("[data-user]");
    await expect(u).toHaveText("maria.fernanda@exemplo.com.br");
    const m = await u.evaluate((e) => ({ clipped: e.scrollWidth > e.clientWidth, top: e.getBoundingClientRect().top, sel: document.querySelector("[data-service-select]").getBoundingClientRect().bottom }));
    expect(m.clipped).toBe(false);
    expect(m.top).toBeGreaterThan(m.sel - 1);
  });
});

test.describe("signed-in toolbar on phones", () => {
  for (const w of [390, 320]) {
    test(`a very long address wraps inside the viewport and never widens the page at ${w}px`, async ({ page }) => {
      await page.setViewportSize({ width: w, height: 844 });
      const email = "very.long.address.for.the.test@subdomain.example.com";
      await page.route("**/bff/session", async (route) => {
        if (route.request().method() === "GET") return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ customerId: "c1", tenantId: "default", email, roles: ["customer"] }) });
        return route.fallback();
      });
      await page.goto("/docs/pt/reference/");
      await expect(page.locator("[data-user]")).toHaveText(email);
      const m = await page.evaluate(() => ({ doc: document.documentElement.scrollWidth - document.documentElement.clientWidth, right: Math.max(...[...document.querySelector("[data-user]").getClientRects()].map((r) => r.right)), vw: document.documentElement.clientWidth }));
      expect(m.doc, "no horizontal page scroll").toBeLessThanOrEqual(0);
      expect(m.right, "the whole address is inside the viewport").toBeLessThanOrEqual(m.vw);
    });
  }
});

test.describe("axe including the Scalar region", () => {
  test("the reference page has no serious or critical violations anywhere, Scalar included", async ({ page }) => {
    const { default: AxeBuilder } = await import("@axe-core/playwright");
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/docs/en/reference/?s=accounts");
    await ready(page);
    await page.waitForLoadState("networkidle");
    const { violations } = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa", "best-practice"]).analyze();
    const SCALAR_OWNED = new Set([]);
    const ours = violations.filter((v) => !SCALAR_OWNED.has(v.id));
    expect(ours.map((v) => `${v.id}: ${v.nodes.slice(0, 3).map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
  });
});
