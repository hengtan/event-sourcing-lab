import { expect, test } from "@playwright/test";

const base = process.env.DOCS_PATH ?? "/docs";

async function switchTo(page, label) {
  await page.locator(".navbar .dropdown").first().hover();
  await page.locator(".navbar .dropdown__menu").getByRole("link", { name: label }).click();
}

test(`opens ${base}, switches language on a guide and on the API reference`, async ({ page }) => {
  await page.goto(`${base}/`);
  await expect(page.getByRole("heading", { level: 1, name: "Event Sourcing Lab" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Referência da API" }).first()).toBeVisible();

  await switchTo(page, "English");
  await expect(page).toHaveURL(new RegExp(`${base}/en/?$`));
  await expect(page.getByRole("link", { name: "API reference" }).first()).toBeVisible();
  await expect(page.getByText("A .NET 9 lab of an event-sourced financial system")).toBeVisible();

  await page.goto(`${base}/en/bff`);
  await expect(page.getByRole("heading", { level: 1 })).toContainText("the browser never sees a token");
  await switchTo(page, "Português");
  await expect(page).toHaveURL(new RegExp(`${base}/bff$`));
  await expect(page.getByRole("heading", { level: 1 })).toContainText("o navegador nunca vê um token");
});

test("the API reference reads the contract in the chosen language", async ({ page }) => {
  await page.goto(`${base}/en/api`);
  await expect(page.getByRole("link", { name: "List the banks a customer can join" }).first()).toBeVisible();
  await switchTo(page, "Português");
  await expect(page).toHaveURL(new RegExp(`${base}/api$`));
  await expect(page.getByRole("link", { name: "Lista os bancos em que o cliente pode se cadastrar" }).first()).toBeVisible();
  await expect(page.getByText("Cadastro de clientes com confirmação de e-mail").first()).toBeVisible();
});

test("the API reference loads nothing from another origin and breaks no security policy", async ({ page, baseURL }) => {
  const foreign = [];
  const violations = [];
  page.on("console", (m) => {
    if (/Content Security Policy|Refused to/i.test(m.text())) violations.push(m.text());
  });
  page.on("request", (r) => {
    if (!r.url().startsWith(baseURL) && !r.url().startsWith("data:") && !r.url().startsWith("blob:")) foreign.push(r.url());
  });
  await page.goto(`${base}/en/api`);
  await expect(page.getByRole("link", { name: "List the banks a customer can join" }).first()).toBeVisible();
  expect(foreign).toEqual([]);
  expect(violations).toEqual([]);
});
