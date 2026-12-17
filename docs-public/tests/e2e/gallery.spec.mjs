import { test, expect } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";

const VIEWPORTS = { desktop: { width: 1440, height: 900 }, phone: { width: 390, height: 844 } };
const TITLES = {
  en: ["See it running", "A transfer that undid itself", "An account and its money", "A transfer that went through"],
  pt: ["Veja funcionando", "Uma transferência que se desfez", "Uma conta e o seu dinheiro", "Uma transferência concluída"],
};

for (const loc of ["en", "pt"]) {
  for (const theme of ["light", "dark"]) {
    for (const [vp, size] of Object.entries(VIEWPORTS)) {
      test(`the home shows the console running, ${loc} ${theme} ${vp}`, async ({ page }) => {
        await page.setViewportSize(size);
        await page.emulateMedia({ colorScheme: theme });
        await page.addInitScript((t) => { try { localStorage.setItem("ls_docs_theme", t); } catch (e) {} }, theme);
        await page.goto(`/docs/${loc}/`);
        const [heading, ...captions] = TITLES[loc];
        const section = page.getByRole("region", { name: heading });
        await section.scrollIntoViewIfNeeded();
        await expect(section.locator("figure")).toHaveCount(3);
        for (const [n, caption] of captions.entries()) await expect(section.locator("figcaption strong").nth(n)).toHaveText(caption);
        const other = theme === "light" ? "dark" : "light";
        await expect(page.locator(`.hero-shot img.only-${other}`)).toBeHidden();
        await expect(page.locator(`.hero-shot img.only-${theme}`)).toBeVisible();
        await expect(section.locator(`.run-zoom.only-${other}`).first()).toBeHidden();
        const shown = section.locator(`.run-zoom.only-${theme} img`);
        await expect(shown).toHaveCount(3);
        for (let i = 0; i < 3; i++) {
          const img = shown.nth(i);
          await img.scrollIntoViewIfNeeded();
          await expect(img).toBeVisible();
          await expect(img).toHaveAttribute("src", new RegExp(`/assets/img/console/${loc}/[a-z-]+-${theme}\\.png$`));
          await expect.poll(() => img.evaluate((el) => el.complete && el.naturalWidth)).toBeGreaterThan(1000);
          const box = await img.boundingBox();
          expect(box.width).toBeLessThanOrEqual(size.width);
        }
        const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
        expect(overflow).toBeLessThanOrEqual(0);
        const { violations } = await new AxeBuilder({ page }).include(".run").withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"]).analyze();
        expect(violations.map((v) => `${v.id}: ${v.nodes.slice(0, 3).map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
      });
    }
  }
}

test("each capture opens at full size and the gallery leads to the demo and to the failing transfer", async ({ page, request }) => {
  await page.goto("/docs/en/");
  const section = page.getByRole("region", { name: "See it running" });
  const zoom = section.getByRole("link", { name: "Open full size: A transfer that undid itself" });
  const href = await zoom.getAttribute("href");
  const png = await request.get(href);
  expect(png.status()).toBe(200);
  expect(png.headers()["content-type"]).toBe("image/png");
  const demo = section.getByRole("link", { name: "Open the live demo" });
  await expect(demo).toHaveAttribute("href", /^https:\/\/lab\.mocktstudio\.com\/?$/);
  await expect(demo).toHaveAttribute("rel", "noopener");
  await section.getByRole("link", { name: "Follow a transfer that fails" }).click();
  await expect(page).toHaveURL(/\/docs\/en\/tour\/4-a-transfer-that-fails\/$/);
  await expect(page.locator("h1")).toHaveCount(1);
});
