import { test, expect } from "@playwright/test";

const EMAIL = process.env.LIVE_TRYIT_EMAIL ?? "smoke@uk.demo.test";
const PASSWORD = process.env.LIVE_TRYIT_PASSWORD ?? "";

test.skip(!process.env.LIVE_DOCS_URL, "set LIVE_DOCS_URL to the origin of the live demo");
test.skip(!PASSWORD, "set LIVE_TRYIT_PASSWORD (read it on the server, never commit or print it)");

async function sendFromScalar(page, section, urlPart) {
  await page.locator(`section[id$="${section}"]`).getByRole("button", { name: /Test Request/i }).click();
  const send = page.getByRole("button", { name: /^Send/ }).first();
  const [response] = await Promise.all([
    page.waitForResponse((r) => r.url().includes(urlPart) && r.request().method() !== "OPTIONS", { timeout: 30_000 }),
    send.click(),
  ]);
  return response;
}

test("Try it works against the live demo: unsigned 401, sign in, read, write, sign out", async ({ page }) => {
  const origin = new URL(process.env.LIVE_DOCS_URL).origin;
  const thirdParty = [];
  page.on("request", (r) => { if (new URL(r.url()).origin !== origin && !r.url().startsWith("data:") && !r.url().startsWith("blob:")) thirdParty.push(r.url()); });

  await page.goto("/docs/en/reference/?s=accounts#tag/accounts/GET/accounts");
  await expect(page.locator("[data-out]")).toBeVisible();

  const unsigned = await sendFromScalar(page, "tag/accounts/GET/accounts", "/api/accounts/accounts");
  expect(unsigned.status(), "an unsigned call is refused").toBe(401);
  await expect(page.locator("#scalar").getByText(/401/).first()).toBeVisible();

  await page.locator("[data-authorize]").click();
  const form = page.locator("[data-signin]");
  await form.locator("input[name=email]").fill(EMAIL);
  await form.locator("input[name=password]").fill(PASSWORD);
  await form.locator("button[type=submit]").click();
  await expect(page.locator("[data-in]")).toContainText(EMAIL);

  const storage = await page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }, document.cookie]));
  expect(storage).not.toContain(PASSWORD);

  await page.goto("/docs/en/reference/?s=accounts#tag/accounts/GET/accounts");
  await expect(page.locator("[data-in]")).toContainText(EMAIL);
  const accounts = await sendFromScalar(page, "tag/accounts/GET/accounts", "/api/accounts/accounts");
  expect(accounts.status(), "list accounts through the reference").toBe(200);

  await page.goto("/docs/en/reference/?s=identity#tag/identity/GET/banks");
  await expect(page.locator("[data-in]")).toContainText(EMAIL);
  const banks = await sendFromScalar(page, "tag/identity/GET/banks", "/api/identity/banks");
  expect(banks.status(), "list banks through the reference").toBe(200);

  const write = await page.evaluate(async () => {
    const h = { "Content-Type": "application/json", Accept: "application/json" };
    const list = await fetch("/api/accounts/accounts", { headers: h });
    const body = await list.json();
    const rows = Array.isArray(body) ? body : body.accounts ?? [];
    let id = rows[0]?.accountId ?? rows[0]?.id;
    let holderId = rows[0]?.holderId;
    const opened = [];
    if (!id) {
      const me = await fetch("/bff/session", { headers: h }).then((r) => r.json());
      holderId = me.customerId;
      const open = await fetch("/api/accounts/accounts", { method: "POST", headers: { ...h, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({ holderId, currency: "GBP" }) });
      opened.push(open.status);
      id = (await open.json()).accountId;
    }
    const dep = await fetch(`/api/accounts/accounts/${id}/deposits`, { method: "POST", headers: { ...h, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({ amount: 1 }) });
    return { list: list.status, opened, deposit: dep.status };
  });
  expect(write.list).toBe(200);
  expect([200, 201]).toContain(write.deposit);

  await page.locator("[data-signout]").click();
  await expect(page.locator("[data-out]")).toBeVisible();
  const after = await page.evaluate(() => fetch("/api/accounts/accounts").then((r) => r.status));
  expect(after, "the session is gone after sign out").toBe(401);
  expect(thirdParty, "no request left the origin").toEqual([]);
});
