import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";

function setting(name: string): string | undefined {
  if (process.env[name]) return process.env[name];
  try {
    const line = readFileSync(resolve(process.cwd(), "../../.env"), "utf8").split("\n").find((l) => l.startsWith(`${name}=`));
    return line?.slice(name.length + 1).trim();
  } catch {
    return undefined;
  }
}

const signingKey = setting("AUTH_SIGNING_KEY");
const bankKey = setting("BANK_API_KEY");
const bankPort = setting("FAKEBANK_PORT") ?? "5090";

function operatorToken(): string {
  const b64 = (o: object) => Buffer.from(JSON.stringify(o)).toString("base64url");
  const now = Math.floor(Date.now() / 1000);
  const head = b64({ alg: "HS256", typ: "JWT" });
  const body = b64({ sub: "ana", role: "operator", tenant: "uk", jti: crypto.randomUUID(), iss: "lab-identity", aud: "lab", iat: now, nbf: now, exp: now + 1500 });
  return `${head}.${body}.${createHmac("sha256", signingKey ?? "").update(`${head}.${body}`).digest("base64url")}`;
}

async function noViolations(page: Page, label: string) {
  await page.evaluate(() => Promise.allSettled(document.getAnimations().filter((a) => a.effect?.getComputedTiming().iterations !== Infinity).map((a) => a.finished)));
  const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`), label).toEqual([]);
}

test.skip(!signingKey || !bankKey, "needs AUTH_SIGNING_KEY and BANK_API_KEY (both are in .env)");

test.beforeEach(async ({ page }) => {
  const session = { token: operatorToken(), customerId: crypto.randomUUID(), email: "ana@example.com", expiresAt: Date.now() + 25 * 60_000 };
  await page.addInitScript((value) => {
    if (!sessionStorage.getItem("lab.session")) sessionStorage.setItem("lab.session", JSON.stringify(value));
    if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", "pt-BR");
  }, session);
});

async function plantStrayTransfer(request: import("@playwright/test").APIRequestContext): Promise<string> {
  const reference = crypto.randomUUID().replaceAll("-", "");
  const planted = await request.post(`http://localhost:${bankPort}/transfers`, {
    headers: { "X-Api-Key": bankKey ?? "" },
    data: { reference, tenantId: "uk", currency: "GBP", amountMinor: 4321, destination: "GB29NWBK60161331926819" },
  });
  expect(planted.ok()).toBe(true);
  return reference;
}

test("an operator finds a difference with the bank, takes it, and closes it with a reason", async ({ page, request }) => {
  const stray = await plantStrayTransfer(request);
  await page.goto("/#/operations");
  await expect(page.getByRole("heading", { name: "O que precisa de uma pessoa" })).toBeVisible();

  await page.getByRole("button", { name: "Comparar com o banco" }).click();
  await expect(page.getByText(/Comparadas \d+ linhas do banco/)).toBeVisible();
  const item = page.getByRole("listitem").filter({ hasText: stray });
  await expect(item).toContainText("O banco liquidou uma transferência que nunca pedimos");
  await expect(item).toContainText("Ninguém assumiu ainda");
  await expect(item).toContainText(/Vence em \d+ h/);

  await item.getByRole("button", { name: "Assumir" }).click();
  await expect(item).toContainText("Responsável: ana@example.com");

  await item.getByRole("button", { name: "Resolver" }).click();
  await item.getByRole("button", { name: "Fechar item" }).click();
  await expect(page.getByRole("alert")).toContainText("Diga o que foi feito antes de fechar o item.");
  await item.getByLabel("O que foi feito?").fill("Transferência de teste feita pelo banco, nada a corrigir.");
  await item.getByRole("button", { name: "Fechar item" }).click();
  await expect(item).toContainText("Resolução: Transferência de teste feita pelo banco, nada a corrigir.");
  await expect(item).toContainText("Fechado no prazo");

  await page.getByRole("button", { name: "Comparar com o banco" }).click();
  await expect(page.getByRole("listitem").filter({ hasText: stray })).toHaveCount(1);
});

test("the operations link is there for staff, and a customer never sees it", async ({ page }) => {
  await page.goto("/#/operations");
  await expect(page.getByRole("navigation").getByRole("link", { name: "Operações" })).toBeVisible();
  const customer = await page.context().newPage();
  await customer.addInitScript(() => {
    const encode = (value: object) => btoa(JSON.stringify(value)).replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
    const exp = Math.floor(Date.now() / 1000) + 600;
    const token = `${encode({ alg: "none", typ: "JWT" })}.${encode({ sub: "x", role: "customer", tenant: "uk", exp })}.sig`;
    sessionStorage.setItem("lab.session", JSON.stringify({ token, customerId: "x", email: "cliente@example.com", expiresAt: Date.now() + 600_000 }));
    localStorage.setItem("lab.locale", "pt-BR");
  });
  await customer.goto("/#/operations");
  await expect(customer.getByRole("navigation").getByRole("link", { name: "Operações" })).toHaveCount(0);
  await expect(customer.getByText("Esta área é da equipe de operações.")).toBeVisible();
});

for (const scheme of ["light", "dark"] as const) {
  test(`the operations screen passes the WCAG AA checks in the ${scheme} theme`, async ({ page, request }) => {
    await page.emulateMedia({ colorScheme: scheme });
    const stray = await plantStrayTransfer(request);
    await page.goto("/#/operations");
    await page.getByRole("button", { name: "Comparar com o banco" }).click();
    const item = page.getByRole("listitem").filter({ hasText: stray });
    await expect(item).toBeVisible();
    await noViolations(page, `operações (${scheme})`);
    await item.getByRole("button", { name: "Assumir" }).click();
    await item.getByRole("button", { name: "Resolver" }).click();
    await expect(item.getByLabel("O que foi feito?")).toBeVisible();
    await noViolations(page, `operações com formulário (${scheme})`);
  });
}
