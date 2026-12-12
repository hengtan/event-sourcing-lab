import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { confirmationToken } from "../src/test/mailbox";

const axe = (page: Page) => new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();

async function open(page: Page, locale: "pt-BR" | "en"): Promise<void> {
  await page.addInitScript((value) => {
    if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", value);
  }, locale);
  await page.goto("/");
}

async function signUp(page: Page, email: string, password: string, labels: { create: string; submit: string; email: string; password: string }): Promise<void> {
  await page.getByRole("button", { name: labels.create }).click();
  await page.getByLabel(labels.email).fill(email);
  await page.getByLabel(labels.password).fill(password);
  await page.getByRole("button", { name: labels.submit }).click();
}

const pt = { create: "Criar uma conta", submit: "Criar conta", email: "E-mail", password: "Senha" };

test("sign up in Portuguese, confirm from the mailbox link, then sign in; the token never stays in the address bar", async ({ page }) => {
  const problems: string[] = [];
  page.on("pageerror", (e) => problems.push(e.message));
  const email = `confirm-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `confirm ${crypto.randomUUID()}`;
  await open(page, "pt-BR");

  await signUp(page, email, password, pt);
  await expect(page.getByRole("heading", { level: 1, name: "Confira seu e-mail" })).toBeFocused();
  await expect(page.getByTestId("sent-to")).toContainText(email);
  expect((await axe(page)).violations).toEqual([]);

  await page.getByRole("button", { name: "Voltar para entrar" }).click();
  await page.getByLabel("E-mail").fill(email);
  await page.getByLabel("Senha").fill(password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("alert")).toContainText("ainda não foi confirmada");

  const token = await confirmationToken(email);
  await page.goto(`/#/confirm-email?token=${token}`);
  await expect(page.getByRole("heading", { level: 1, name: "E-mail confirmado" })).toBeFocused();
  expect(page.url()).not.toContain(token);
  expect(await page.evaluate(() => window.location.hash)).toBe("");
  expect((await axe(page)).violations).toEqual([]);

  await page.getByRole("button", { name: "Entrar" }).click();
  await page.getByLabel("E-mail").fill(email);
  await page.getByLabel("Senha").fill(password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("navigation", { name: "Principal" })).toBeVisible();
  expect(problems).toEqual([]);
});

test("the same link a second time says the link did not work and offers a new one, in English", async ({ page }) => {
  const email = `replay-${crypto.randomUUID().slice(0, 8)}@example.com`;
  await open(page, "en");
  await signUp(page, email, `replay ${crypto.randomUUID()}`, { create: "Create an account", submit: "Create account", email: "Email", password: "Password" });
  await expect(page.getByRole("heading", { level: 1, name: "Check your email" })).toBeVisible();
  const token = await confirmationToken(email);

  await page.goto(`/#/confirm-email?token=${token}`);
  await expect(page.getByRole("heading", { level: 1, name: "Email confirmed" })).toBeVisible();
  await page.goto("/");
  await page.goto(`/#/confirm-email?token=${token}`);

  await expect(page.getByRole("heading", { level: 1, name: "This link did not work" })).toBeFocused();
  await expect(page.getByRole("alert")).toContainText("invalid, expired or was already used");
  expect((await axe(page)).violations).toEqual([]);
  await page.getByLabel("Email").fill(email);
  await page.getByRole("button", { name: "Resend the confirmation email" }).click();
  await expect(page.getByRole("status")).toContainText("we sent the email again");
});

test("registering an address that already has an account looks the same and the owner gets a notice instead of a link", async ({ page }) => {
  const email = `owner-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `owner ${crypto.randomUUID()}`;
  await open(page, "pt-BR");
  await signUp(page, email, password, pt);
  await page.goto(`/#/confirm-email?token=${await confirmationToken(email)}`);
  await expect(page.getByRole("heading", { level: 1, name: "E-mail confirmado" })).toBeVisible();
  await page.goto("/");

  await signUp(page, email, "uma senha completamente diferente", pt);

  await expect(page.getByRole("heading", { level: 1, name: "Confira seu e-mail" })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveCount(0);
  const search = `${process.env.MAILPIT_URL ?? "http://localhost:8025"}/api/v1/search?query=${encodeURIComponent(`to:${email} subject:conta`)}`;
  await expect
    .poll(async () => {
      const notice = (await (await fetch(search)).json()) as { messages?: { Subject: string }[] };
      return notice.messages?.some((m) => m.Subject === "Você já tem uma conta") ?? false;
    })
    .toBe(true);
});
