import { test, expect } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";

const PAGES = [
  ["home", ""],
  ["requirements", "requirements/"],
  ["failures", "failures/"],
  ["walkthrough", "walkthrough/"],
  ["delivery", "delivery/"],
  ["overview", "tour/"],
  ...[...Array(9)].map((_, i) => [`step-${i + 1}`, `tour/${i + 1}-${["what-this-is", "system-at-a-glance", "the-money-path", "a-transfer-that-fails", "tenants-and-the-bank-port", "reliability", "security", "ai-assisted-engineering", "scope-and-limits"][i]}/`]),
  ["architecture", "architecture/"],
  ["module", "architecture/accounts/guide/"],
  ["decisions", "decisions/"],
  ["updates", "updates/"],
  ["policy", "change-policy/"],
  ["reference", "reference/"],
];
const VIEWPORTS = { desktop: { width: 1440, height: 900 }, mobile: { width: 390, height: 844 } };

for (const loc of ["en", "pt"]) {
  for (const theme of ["light", "dark"]) {
    for (const [vp, size] of Object.entries(VIEWPORTS)) {
      test.describe(`${loc} ${theme} ${vp}`, () => {
        test.use({ viewport: size, colorScheme: theme });
        for (const [name, path] of PAGES) {
          test(`${name} has no axe violations`, async ({ page }) => {
            await page.addInitScript((t) => { try { localStorage.setItem("ls_docs_theme", t); } catch (e) {} }, theme);
            await page.goto(`/docs/${loc}/${path}`);
            await page.waitForLoadState("networkidle");
            if (name === "reference") await page.waitForSelector("#scalar .scalar-app, #scalar [class*=scalar]", { timeout: 20_000 });
            let axe = new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"]);
            if (name === "reference") axe = axe.exclude("#scalar");
            const { violations } = await axe.analyze();
            expect(violations.map((v) => `${v.id}: ${v.nodes.slice(0, 3).map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
          });
        }
      });
    }
  }
}

test("the page has one h1, landmarks and no horizontal overflow on mobile", async ({ page }) => {
  await page.setViewportSize(VIEWPORTS.mobile);
  for (const path of ["", "requirements/", "tour/3-the-money-path/", "architecture/ledger/", "decisions/", "updates/"]) {
    await page.goto(`/docs/en/${path}`);
    await expect(page.locator("h1")).toHaveCount(1);
    await expect(page.locator("main")).toHaveCount(1);
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow, `horizontal overflow on ${path}`).toBeLessThanOrEqual(0);
  }
});

test("reduced motion removes transitions", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/docs/en/tour/2-system-at-a-glance/");
  const dur = await page.locator(".btn").first().evaluate((el) => getComputedStyle(el).transitionDuration);
  expect(parseFloat(dur)).toBeLessThan(0.001);
});
