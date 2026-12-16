import { expect, test, type APIRequestContext, type Page } from "@playwright/test";
import { registerAndSignIn, throughBff } from "./bff";

const recording = process.env.E2E_TOUR === "1";

test.skip(!recording, "records the 12-minute tour as a video; the CI sets E2E_TOUR=1 in its own step and keeps the recording as an artifact");
test.use({ video: { mode: "on", size: { width: 1280, height: 720 } }, viewport: { width: 1280, height: 720 } });
test.setTimeout(180_000);

const pause = (page: Page) => page.waitForTimeout(1_500);
const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

async function balanceOf(request: APIRequestContext, id: string): Promise<number> {
  return (await (await request.get(`/api/accounts/accounts/${id}/ledger`)).json()).balance as number;
}

test("the five stops of the 12-minute tour, recorded in the console against the running services", async ({ page }) => {
  const user = await registerAndSignIn(page, "tour", "en");
  const request = throughBff(page.request);
  const opened = await request.post("/api/accounts/accounts", { headers: key(), data: { holderId: user.customerId, currency: "BRL" } });
  const account = (await opened.json()).accountId as string;

  await test.step("1. The balance is a sum of events", async () => {
    await page.goto(`/#/accounts/${account}`);
    await expect(page.getByRole("heading", { name: "Your balance" })).toBeVisible();
    await page.getByLabel("Amount", { exact: true }).fill("150.00");
    await page.getByRole("button", { name: "Confirm", exact: true }).click();
    await expect(page.getByTestId("balance")).toContainText("150.00");
    await page.getByRole("button", { name: "Withdraw", exact: true }).click();
    await page.getByLabel("Amount", { exact: true }).fill("40.00");
    await page.getByRole("button", { name: "Confirm", exact: true }).click();
    await expect(page.getByTestId("balance")).toContainText("110.00");
    const events = page.getByRole("list", { name: "Account events" });
    await expect(events).toContainText("Deposit");
    await expect(events).toContainText("Withdrawal");

    const repeated = key();
    const first = await request.post(`/api/accounts/accounts/${account}/deposits`, { headers: repeated, data: { amount: 10 } });
    const again = await request.post(`/api/accounts/accounts/${account}/deposits`, { headers: repeated, data: { amount: 10 } });
    expect(again.status(), "the repeated key gets the original answer").toBe(first.status());
    expect(await balanceOf(request, account), "the repeated key moved the money once").toBe(120);
    await page.reload();
    await expect(page.getByTestId("balance")).toContainText("120.00");
    await pause(page);
  });

  await test.step("2. A transfer that fails halfway", async () => {
    await page.goto("/#/transfers");
    await page.getByRole("combobox", { name: "Source account" }).click();
    await page.getByRole("option", { name: new RegExp(account.slice(-4)) }).click();
    await page.getByRole("combobox", { name: "Destination account" }).click();
    await page.getByRole("option", { name: /Someone else/ }).click();
    await page.getByLabel("Destination account identifier").fill(crypto.randomUUID());
    await page.getByLabel("Amount", { exact: true }).fill("25.00");
    await page.getByRole("button", { name: "Review transfer" }).click();
    await page.getByRole("button", { name: "Confirm transfer" }).click();
    await expect(page.getByRole("heading", { name: "Transfer undone" })).toBeVisible();
    await expect(page.getByText("One of the accounts does not exist.")).toBeVisible();
    await expect.poll(() => balanceOf(request, account), { message: "the debit came back to the source" }).toBe(120);
    await pause(page);
  });

  await test.step("3. The ledger always balances", async () => {
    await page.goto(`/#/accounts/${account}`);
    await expect(page.getByTestId("balance")).toContainText("120.00");
    await page.getByRole("button", { name: "Ledger", exact: true }).click();
    await expect(page.getByTestId("chart-summary")).toContainText("Largest money in");
    await pause(page);
  });

  await test.step("4. Break it on purpose", async () => {
    await page.getByLabel("Amount", { exact: true }).fill("9999.00");
    await page.getByRole("button", { name: "Withdraw", exact: true }).click();
    await page.getByRole("button", { name: "Confirm", exact: true }).click();
    await expect(page.getByRole("alert")).toContainText("Insufficient funds for this operation.");
    await expect(page.getByTestId("balance")).toContainText("120.00");
    await pause(page);
  });

  await test.step("5. Tenants, the browser and the limits", async () => {
    const cookies = await page.context().cookies();
    expect(cookies.length, "the browser holds a session cookie").toBeGreaterThan(0);
    expect(cookies.filter((c) => !c.httpOnly).map((c) => c.name), "every cookie is HttpOnly").toEqual([]);
    const stored = await page.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }));
    expect(stored, "no token in the browser storage").not.toMatch(/eyJ[\w-]{10,}\.[\w-]{10,}/);
    await page.goto(`/#/accounts/${crypto.randomUUID()}`);
    await page.reload();
    await expect(page.getByRole("heading", { level: 1, name: "Account not found" })).toBeVisible();
    await pause(page);
  });
});
