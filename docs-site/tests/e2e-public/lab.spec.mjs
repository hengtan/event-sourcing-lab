import { expect, test } from "@playwright/test";

const password = process.env.DEMO_PASSWORD ?? "";

function watch(page) {
  const violations = [];
  page.on("console", (m) => {
    if (/Content Security Policy|Refused to/i.test(m.text())) violations.push(m.text());
  });
  page.on("pageerror", (e) => violations.push(e.message));
  return violations;
}

test("the diagram gallery shows real images under the docs CSP", async ({ page }) => {
  const violations = watch(page);
  await page.goto("/docs/diagrams");
  const image = page.locator("main img").first();
  await expect(image).toBeVisible();
  expect(await image.evaluate((el) => el.naturalWidth)).toBeGreaterThan(0);
  expect(violations).toEqual([]);
});

test("the console and the docs live side by side on one origin", async ({ page }) => {
  test.skip(!password, "set DEMO_PASSWORD");
  const violations = watch(page);
  await page.addInitScript(() => localStorage.setItem("lab.locale", "en"));
  await page.goto("/");
  await page.getByLabel(/e-?mail/i).fill("ana@uk.demo.test");
  await page.getByLabel(/password/i).fill(password);
  await page.getByRole("button", { name: /^sign in$/i }).click();
  await expect(page.getByRole("button", { name: /^Menu for / })).toBeVisible();
  await page.goto("/docs/en/");
  await expect(page.getByRole("heading", { level: 1, name: "Event Sourcing Lab" })).toBeVisible();
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu for / })).toBeVisible();
  expect(violations).toEqual([]);
});
