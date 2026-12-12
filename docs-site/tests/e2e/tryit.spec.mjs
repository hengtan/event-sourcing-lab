import { expect, test } from "@playwright/test";

test("Try it sends a real call to a service and shows its answer", async ({ page }) => {
  await page.goto("/docs/en/api");
  await page.getByRole("link", { name: "List the banks a customer can join" }).first().click();
  await page.getByRole("button", { name: /Test Request/i }).first().click();
  await page.getByRole("button", { name: /^Send/i }).first().click();
  await expect(page.getByRole("link", { name: "200 OK" })).toBeVisible();
  await expect(page.getByText('"Banco Aurora BR"')).toBeVisible();
  await expect(page.getByText('"Harbour Bank UK"')).toBeVisible();
});
