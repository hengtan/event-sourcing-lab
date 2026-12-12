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

test("the public docs show real diagrams under their own CSP", async ({ page }) => {
  const violations = watch(page);
  await page.goto("/docs/en/architecture/");
  const image = page.locator("main img:visible").first();
  await expect(image).toBeVisible();
  expect(await image.evaluate((el) => el.naturalWidth)).toBeGreaterThan(0);
  expect(violations).toEqual([]);
});

test("the study edition is behind a login and does not leak without it", async ({ request }) => {
  for (const path of ["/estudo/", "/estudo/en/", "/estudo/assets/js/main.js"]) {
    const res = await request.get(path);
    expect(res.status(), path).toBe(401);
    expect(res.headers()["www-authenticate"] ?? "").toMatch(/basic/i);
  }
});

test("the study edition opens with the credentials from the server environment", async ({ browser }) => {
  const user = process.env.STUDY_BASIC_AUTH_USER ?? "";
  const pass = process.env.STUDY_BASIC_AUTH_PASSWORD ?? "";
  test.skip(!user || !pass, "set STUDY_BASIC_AUTH_USER and STUDY_BASIC_AUTH_PASSWORD");
  const context = await browser.newContext({ httpCredentials: { username: user, password: pass } });
  const page = await context.newPage();
  await page.goto("/estudo/");
  await expect(page.getByText("Study edition (private)").first()).toBeVisible();
  await context.close();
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
  await expect(page.getByRole("heading", { level: 1 })).toContainText("money platform");
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu for / })).toBeVisible();
  expect(violations).toEqual([]);
});
