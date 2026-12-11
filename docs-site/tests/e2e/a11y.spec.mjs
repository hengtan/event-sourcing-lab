import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";

const pages = [
  ["home pt-BR", "/docs/"],
  ["home en", "/docs/en/"],
  ["guide pt-BR", "/docs/seguranca-web"],
  ["guide en", "/docs/en/seguranca-web"],
  ["API reference pt-BR", "/docs/api"],
  ["API reference en", "/docs/en/api"],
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
