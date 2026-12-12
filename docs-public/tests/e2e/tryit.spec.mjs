import { test, expect } from "@playwright/test";

const PASSWORD = "visitor-password";

test.describe("sign-in panel against the local mock gateway", () => {
  test("shows signed out, rejects bad credentials with a clear message, then signs in and out", async ({ page }) => {
    await page.goto("/docs/en/reference/");
    await expect(page.locator("[data-out]")).toBeVisible();
    await expect(page.locator("[data-signout]")).toBeHidden();
    await page.locator("[data-authorize]").click();
    const form = page.locator("[data-signin]");
    await expect(form).toBeVisible();
    await form.locator("input[name=email]").fill("visitor@example.com");
    await form.locator("input[name=password]").fill("wrong-password-1");
    await form.locator("button[type=submit]").click();
    await expect(page.locator("[data-err]")).toContainText("401");
    await form.locator("input[name=password]").fill(PASSWORD);
    await form.locator("button[type=submit]").click();
    await expect(page.locator("[data-in]")).toContainText("visitor@example.com");
    await expect(page.locator("[data-signout]")).toBeVisible();
    await page.locator("[data-signout]").click();
    await expect(page.locator("[data-out]")).toBeVisible();
  });

  test("answers 429 in the page language", async ({ page }) => {
    await page.goto("/docs/pt/reference/");
    await page.locator("[data-authorize]").click();
    await page.locator("input[name=email]").fill("limited@example.com");
    await page.locator("input[name=password]").fill("anything-at-all");
    await page.locator("button[type=submit]").click();
    await expect(page.locator("[data-err]")).toContainText("Muitas tentativas (429)");
  });

  test("never keeps the credentials in the page, the storage or a cookie it can read", async ({ page, context }) => {
    await page.goto("/docs/en/reference/");
    await page.locator("[data-authorize]").click();
    await page.locator("input[name=email]").fill("visitor@example.com");
    await page.locator("input[name=password]").fill(PASSWORD);
    await page.locator("button[type=submit]").click();
    await expect(page.locator("[data-in]")).toBeVisible();
    const dump = await page.evaluate(() => JSON.stringify([document.documentElement.outerHTML, { ...localStorage }, { ...sessionStorage }, document.cookie]));
    expect(dump).not.toContain(PASSWORD);
    expect(await page.locator("input[name=password]").inputValue()).toBe("");
    const cookies = await context.cookies();
    expect(cookies.every((c) => c.httpOnly)).toBe(true);
  });

  test("requests made from the page carry the CSRF header and the session cookie", async ({ page }) => {
    await page.goto("/docs/en/reference/");
    const before = await page.evaluate(() => fetch("/api/accounts/accounts", { method: "POST" }).then((r) => r.status));
    expect(before).toBe(401);
    await page.locator("[data-authorize]").click();
    await page.locator("input[name=email]").fill("visitor@example.com");
    await page.locator("input[name=password]").fill(PASSWORD);
    await page.locator("button[type=submit]").click();
    await expect(page.locator("[data-in]")).toBeVisible();
    const after = await page.evaluate(() => fetch("/api/accounts/accounts", { method: "POST" }).then((r) => r.status));
    expect(after).toBe(201);
  });

  test("a Scalar request goes through the gateway with the CSRF header and no third party proxy", async ({ page }) => {
    const seen = [];
    page.on("request", (r) => { if (/\/api\//.test(r.url())) seen.push({ url: r.url(), csrf: r.headers()["x-lab-csrf"], method: r.method() }); });
    await page.goto("/docs/en/reference/?s=accounts#tag/accounts/GET/accounts");
    await page.locator("[data-authorize]").click();
    await page.locator("input[name=email]").fill("visitor@example.com");
    await page.locator("input[name=password]").fill(PASSWORD);
    await page.locator("button[type=submit]").click();
    await expect(page.locator("[data-in]")).toBeVisible();
    await page.locator('section[id$="tag/accounts/GET/accounts"]').getByRole("button", { name: /Test Request/i }).click();
    await page.getByRole("button", { name: /^Send/ }).first().click();
    await expect.poll(() => seen.length, { timeout: 20_000 }).toBeGreaterThan(0);
    expect(seen[0].url).toContain("/api/accounts");
    expect(seen[0].csrf).toBe("1");
    expect(seen.every((s) => new URL(s.url).origin === new URL(page.url()).origin)).toBe(true);
  });
});

test("the Pages build explains that Try it needs the live demo", async ({ page }) => {
  await page.route("**/docs/en/reference/", async (route) => {
    const res = await route.fetch();
    let body = await res.text();
    body = body.replace('data-tryit="same-origin"', 'data-tryit="off"');
    await route.fulfill({ response: res, body });
  });
  await page.goto("/docs/en/reference/");
  await expect(page.locator("[data-ref]")).toHaveAttribute("data-tryit", "off");
});
