import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";

const base = process.env.DOCS_PATH ?? "/docs";

const pages = [
  ["home pt-BR", `${base}/`],
  ["home en", `${base}/en/`],
  ["guide pt-BR", `${base}/seguranca-web`],
  ["guide en", `${base}/en/seguranca-web`],
  ["API reference pt-BR", `${base}/api`],
  ["API reference en", `${base}/en/api`],
];

for (const scheme of ["light", "dark"]) {
  for (const [name, path] of pages) {
    test(`axe finds nothing on ${name} in ${scheme}`, async ({ page }) => {
      await page.emulateMedia({ colorScheme: scheme });
      await page.goto(path);
      await expect(page.locator("html")).toHaveAttribute("data-theme", scheme);
      if (path.endsWith("api")) await expect(page.locator(".scalar-app").first()).toBeVisible();
      await page.waitForTimeout(500);
      const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
      expect(results.violations.map((v) => `${v.id}: ${v.nodes.length} nodes, first ${v.nodes[0].target.join(" ")}`)).toEqual([]);
    });
  }
}
