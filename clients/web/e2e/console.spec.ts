import AxeBuilder from "@axe-core/playwright";
import { expect, test as base, type APIRequestContext, type Page } from "@playwright/test";
import { registerAndSignIn, restockAsStaff, sameSiteHeaders, throughBff } from "./bff";

const current = { customerId: "", email: "" };

const test = base.extend<{ watch: void; user: void }>({
  request: async ({ page }, use) => use(throughBff(page.request)),
  user: [
    async ({ page }, use) => {
      const user = await registerAndSignIn(page);
      Object.assign(current, { customerId: user.customerId, email: user.email });
      await use();
    },
    { auto: true },
  ],
  watch: [
    async ({ page }, use) => {
      const problems: string[] = [];
      page.on("pageerror", (e) => problems.push(`erro na página: ${e.message}`));
      page.on("requestfailed", (r) => {
        const why = r.failure()?.errorText ?? "";
        if (!why.includes("ERR_ABORTED")) problems.push(`requisição falhou: ${r.url()} ${why}`);
      });
      await use();
      expect(problems).toEqual([]);
    },
    { auto: true },
  ],
});

async function chooseLanguage(page: Page, language: "English" | "Português"): Promise<void> {
  await page.getByRole("button", { name: /^(Menu de|Menu for) / }).click();
  await page.getByRole("menuitem", { name: /^(Idioma|Language)/ }).click();
  await page.getByRole("menuitemradio", { name: language }).click();
  await page.keyboard.press("Escape");
}

async function signOut(page: Page): Promise<void> {
  await page.getByRole("button", { name: /^(Menu de|Menu for) / }).click();
  await page.getByRole("menuitem", { name: /^(Sair|Sign out)$/ }).click();
}

const key = () => ({ "Idempotency-Key": crypto.randomUUID() });

async function openAccount(request: APIRequestContext, funded = 0): Promise<string> {
  const opened = await request.post(`/api/accounts/accounts`, { headers: { ...key() }, data: { holderId: current.customerId, currency: "BRL" } });
  const id = (await opened.json()).accountId as string;
  if (funded) await request.post(`/api/accounts/accounts/${id}/deposits`, { headers: { ...key() }, data: { amount: funded } });
  return id;
}

async function placeOrder(request: APIRequestContext, email: string) {
  const customerId = current.customerId;
  const sku = `SKU-E2E-${crypto.randomUUID().slice(0, 8)}`;
  expect((await request.put(`/api/inventory/stock/${sku}`, { data: { available: 5 } })).status(), "a customer cannot set stock").toBe(403);
  await restockAsStaff(request, sku, 5);
  const placed = await request.post(`/api/orders/orders`, {
    headers: { ...key() },
    data: { customerId, customerEmail: email, lines: [{ sku, quantity: 1, unitPrice: 30 }] },
  });
  const orderId = (await placed.json()).orderId as string;
  await expect
    .poll(async () => (await (await request.get(`/api/orders/orders/${orderId}`, )).json()).status, { timeout: 30_000 })
    .not.toBe("Pending");
  return { orderId, customerId, sku };
}

async function noViolations(page: Page, label: string) {
  await page.evaluate(() => Promise.allSettled(document.getAnimations().filter((a) => a.effect?.getComputedTiming().iterations !== Infinity).map((a) => a.finished)));
  const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(
    result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`),
    label,
  ).toEqual([]);
}

async function pickAccount(page: Page, label: string, option: string | RegExp) {
  await page.getByRole("combobox", { name: label }).click();
  await page.getByRole("option", { name: option }).click();
}

async function tallFields(page: Page): Promise<string[]> {
  return page.evaluate(() =>
    [...document.querySelectorAll(".control-input")].filter((i) => i.getBoundingClientRect().height > 72).map((i) => i.getAttribute("aria-label") ?? (i as HTMLInputElement).type),
  );
}

test("opens an account, deposits and withdraws, and the timeline matches the balance", async ({ page }) => {
  await page.goto("/");
  await page.getByRole("button", { name: "Abrir uma conta" }).click();
  await expect(page.getByRole("heading", { name: "Seu saldo" })).toBeVisible();
  await expect(page.getByTestId("balance")).toContainText("0,00");

  await page.getByLabel("Valor").fill("150,00");
  await page.getByRole("button", { name: "Confirmar" }).click();
  await expect(page.getByTestId("balance")).toContainText("150,00");
  await expect(page.getByText("Depósito", { exact: true })).toBeVisible();

  await page.getByRole("button", { name: "Sacar" }).click();
  await page.getByLabel("Valor").fill("40,00");
  await page.getByRole("button", { name: "Confirmar" }).click();
  await expect(page.getByTestId("balance")).toContainText("110,00");
  const timeline = page.getByRole("list", { name: "Eventos da conta" });
  await expect(timeline).toContainText("Saque");
  await expect(timeline).toContainText("−R$");
  await expect(timeline).not.toContainText("−-");
  const deposit = timeline.locator("li.row-item", { hasText: "Depósito" });
  const withdrawal = timeline.locator("li.row-item", { hasText: "Saque" });
  await expect(deposit.locator(".amount-fig")).toHaveCSS("color", "rgb(11, 122, 75)");
  await expect(withdrawal.locator(".amount-fig")).toHaveCSS("color", "rgb(180, 35, 24)");
  await page.getByRole("button", { name: "Razão", exact: true }).click();
  await expect(page.getByTestId("chart-summary")).toContainText("+R$ 150,00");
  await expect(page.getByTestId("chart-summary")).toContainText("−R$ 40,00");
  await expect(page.getByLabel("Resumo do extrato")).toHaveCount(0);
  await expect(page.getByText("Sincronizado")).toBeVisible();
  await page.getByText("Saldo em uma data anterior").click();
  await expect(page.getByLabel("Voltar no tempo")).toBeVisible();

  await page.getByRole("button", { name: "Cartão" }).click();
  await page.getByLabel("Estabelecimento").fill("Padaria Central");
  await page.getByLabel("Valor").fill("20,00");
  await page.getByRole("button", { name: "Confirmar" }).click();
  await expect(page.getByTestId("balance")).toContainText("90,00");
  await expect(timeline.locator("li.row-item", { hasText: "Padaria Central" })).toContainText("Compra no cartão");
  await page.getByRole("button", { name: "Saídas" }).click();
  await expect(timeline).toContainText("Padaria Central");
  await expect(timeline).not.toContainText("Depósito");
});

test("refuses an overdraft in plain words and keeps the balance", async ({ page, request }) => {
  const id = await openAccount(request, 50);
  await page.goto(`/#/accounts/${id}`);
  await expect(page.getByTestId("balance")).toContainText("50,00");
  await page.getByRole("button", { name: "Sacar" }).click();
  await page.getByLabel("Valor").fill("80,00");
  await page.getByRole("button", { name: "Confirmar" }).click();
  await expect(page.getByRole("alert")).toContainText("Saldo insuficiente");
  await expect(page.getByTestId("balance")).toContainText("50,00");
});

test("a transfer between two accounts completes every step of the saga", async ({ page, request }) => {
  const from = await openAccount(request, 100);
  const to = await openAccount(request);
  await page.goto("/#/transfers");
  await pickAccount(page, "Conta de origem", new RegExp(from.slice(-4)));
  await pickAccount(page, "Conta de destino", new RegExp(to.slice(-4)));
  await page.getByLabel("Valor").fill("40,00");
  await page.getByRole("button", { name: "Revisar transferência" }).click();
  await page.getByRole("button", { name: "Confirmar transferência" }).click();
  await expect(page.getByRole("heading", { name: "Transferência concluída" })).toBeVisible();
  const steps = page.getByRole("list", { name: "Etapas da transferência" });
  await expect(steps.getByText("Feito")).toHaveCount(3);
});

test("a transfer to a missing account is compensated and the money comes back", async ({ page, request }) => {
  const from = await openAccount(request, 100);
  await page.goto("/#/transfers");
  await pickAccount(page, "Conta de origem", new RegExp(from.slice(-4)));
  await pickAccount(page, "Conta de destino", /Outra pessoa/);
  await page.getByLabel("Identificador da conta de destino").fill(crypto.randomUUID());
  await page.getByLabel("Valor").fill("25,00");
  await page.getByRole("button", { name: "Revisar transferência" }).click();
  await page.getByRole("button", { name: "Confirmar transferência" }).click();
  await expect(page.getByRole("heading", { name: "Transferência desfeita" })).toBeVisible();
  await expect(page.getByText("Uma das contas não existe.")).toBeVisible();
  await expect(page.getByText("Desfeito, depois de feito")).toBeVisible();
  await expect(page.getByText("Falhou", { exact: true })).toBeVisible();
  const ledger = await (await request.get(`/api/accounts/accounts/${from}/ledger`, )).json();
  expect(ledger.balance).toBe(100);
});

test("an order without stock is cancelled, and with stock it completes and every service reacts", async ({ page, request }) => {
  const sku = `SKU-E2E-${crypto.randomUUID().slice(0, 8)}`;
  await page.goto("/#/orders");
  await page.getByLabel("SKU").fill(sku);
  await page.getByRole("button", { name: "Fazer o pedido" }).click();
  await expect(page.getByRole("heading", { name: "Pedido cancelado" })).toBeVisible();
  await expect(page.getByText(`Sem estoque de ${sku}. Nada foi cobrado.`)).toBeVisible();

  await page.goto("/#/orders");
  await page.getByLabel("SKU").fill(sku);
  await page.getByRole("button", { name: "Repor estoque (10)" }).click();
  await expect(page.getByText("Só a equipe de operação pode repor o estoque.")).toBeVisible();
  await restockAsStaff(request, sku, 10);
  await page.getByRole("button", { name: "Fazer o pedido" }).click();
  await expect(page.getByRole("heading", { name: "Pedido concluído" })).toBeVisible();
  const reactions = page.getByRole("list", { name: "Quem já reagiu" });
  await expect(reactions).toContainText("Aprovado");
  await expect(reactions).toContainText("NF-");
  await expect(reactions).toContainText("mensagem enviada");
});

test("the command bar opens with the keyboard, finds the owner of a pasted id and returns focus on escape", async ({ page, request }) => {
  const { orderId } = await placeOrder(request, "cmd@example.com");
  await page.goto("/");
  // The screens load on demand, so the shell and its shortcut arrive a moment after the page's load event.
  await expect(page.getByRole("button", { name: /^Buscar ou ir para/ })).toBeVisible();
  await page.keyboard.press("ControlOrMeta+k");
  const dialog = page.getByRole("dialog", { name: "Comandos" });
  await expect(dialog).toBeVisible();
  await expect(page.getByLabel("Comando ou identificador")).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("button", { name: /^Buscar ou ir para/ })).toBeFocused();

  await page.keyboard.press("ControlOrMeta+k");
  await page.getByLabel("Comando ou identificador").fill(orderId);
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(new RegExp(`#/orders/${orderId}$`));
  await expect(page.getByRole("heading", { name: "Pedido concluído" })).toBeVisible();
});

test("erasing the personal data keeps the order and hides the e-mail", async ({ page, request }) => {
  const email = "apagar-e2e@example.com";
  const { orderId, customerId } = await placeOrder(request, email);
  await page.goto("/#/privacy");
  await page.getByLabel("Identificador do cliente").fill(customerId);
  await page.getByLabel("Identificador do pedido").fill(orderId);
  await page.getByRole("button", { name: "Consultar pedido" }).click();
  await expect(page.getByRole("list", { name: "Mensagens enviadas" })).toContainText(email);
  await page.getByRole("button", { name: "Apagar dados pessoais" }).click();
  await page.getByRole("button", { name: "Sim, apagar" }).click();
  await expect(page.getByRole("list", { name: "Mensagens enviadas" })).toContainText("Dado apagado");
  await expect(page.getByRole("heading", { name: "Pedido concluído" })).toBeVisible();
  await expect(page.locator("body")).not.toContainText(email);
});

test("the whole flow works in English, with the bank currency and no Portuguese left over", async ({ page, request }) => {
  const id = await openAccount(request, 0);
  await page.goto(`/#/accounts/${id}`);
  await chooseLanguage(page, "English");
  await expect(page.locator("html")).toHaveAttribute("lang", "en");
  await expect(page.getByRole("heading", { name: "Your balance" })).toBeVisible();
  await page.getByLabel("Amount", { exact: true }).fill("150.00");
  await page.getByRole("button", { name: "Confirm" }).click();
  await expect(page.getByTestId("balance")).toContainText("150.00");
  await expect(page.getByRole("list", { name: "Account events" })).toContainText("Deposit");
  await page.getByRole("button", { name: "Ledger", exact: true }).click();
  await expect(page.getByTestId("chart-summary")).toContainText("Largest money in");
  await expect(page.getByLabel("Statement summary")).toHaveCount(0);
  await page.getByLabel("Amount", { exact: true }).fill("9999.00");
  await page.getByRole("button", { name: "Withdraw" }).click();
  await page.getByRole("button", { name: "Confirm" }).click();
  await expect(page.getByRole("alert")).toContainText("Insufficient funds for this operation.");
  const text = await page.locator("body").innerText();
  for (const word of ["Saldo", "Depositar", "Entradas", "Saídas", "Conta corrente", "laboratório"]) expect(text, word).not.toContain(word);
  await noViolations(page, "account in English");
  for (const [url, heading] of [["/", "Your accounts"], ["/#/transfers", "Move money between accounts"], ["/#/orders", "Place an order"], ["/#/security", "Your account"]]) {
    await page.goto(url!);
    await expect(page.getByRole("heading", { name: heading })).toBeVisible();
    await noViolations(page, `${heading} in English`);
  }
  await signOut(page);
  await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
  await noViolations(page, "sign in in English");
});

test("the language choice survives a reload", async ({ page }) => {
  await page.goto("/");
  await chooseLanguage(page, "English");
  await page.reload();
  await expect(page.getByRole("heading", { name: "Your accounts" })).toBeVisible();
  await expect(page.locator("html")).toHaveAttribute("lang", "en");
  await chooseLanguage(page, "Português");
  await expect(page.getByRole("heading", { name: "Suas contas" })).toBeVisible();
});

test("the keyboard reaches the skip link first and it moves focus to the content", async ({ page }) => {
  await page.goto("/");
  const skip = page.getByRole("button", { name: "Pular para o conteúdo" });
  await expect(skip).toBeAttached();
  await page.keyboard.press("Tab");
  await expect(skip).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.locator("main")).toBeFocused();
});

for (const scheme of ["light", "dark"] as const) {
  test(`every screen passes the WCAG AA checks in the ${scheme} theme`, async ({ page, request }) => {
    await page.emulateMedia({ colorScheme: scheme });
    const id = await openAccount(request, 80);
    const { orderId } = await placeOrder(request, "a11y@example.com");
    const screens: [string, string, string | RegExp][] = [
      ["/", "Suas contas", "Suas contas"],
      [`/#/accounts/${id}`, "Seu saldo", "conta"],
      ["/#/transfers", "Mover dinheiro entre contas", "transferência"],
      ["/#/orders", "Fazer um pedido", "pedido"],
      [`/#/orders/${orderId}`, "Pedido concluído", "pedido concluído"],
      ["/#/stock", "Quanto há de cada item", "estoque"],
      ["/#/privacy", "O dado sumiu e o pedido ficou?", "privacidade"],
      ["/#/workshop", "A leitura é reconstruível?", "oficina"],
    ];
    for (const [url, heading, label] of screens) {
      await page.goto(url);
      await expect(page.getByRole("heading", { name: heading })).toBeVisible();
      await noViolations(page, `${label} (${scheme})`);
      await expect(await tallFields(page), `campos altos demais em ${label} (${scheme})`).toEqual([]);
    }
    await page.keyboard.press("ControlOrMeta+k");
    await expect(page.getByRole("dialog", { name: "Comandos" })).toBeVisible();
    await noViolations(page, `barra de comandos (${scheme})`);
    await page.keyboard.press("Escape");
    await signOut(page);
    await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
    await noViolations(page, `entrada (${scheme})`);
    await expect(await tallFields(page), `campos altos demais na entrada (${scheme})`).toEqual([]);
  });
}

test("signing out revokes the session on the server, not only in the browser: the cookie that was stolen before stops working", async ({ page, playwright }) => {
  await page.goto("/#/");
  const cookie = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"));
  expect(cookie, "the session cookie exists").toBeDefined();
  const thief = await playwright.request.newContext({ baseURL: "http://localhost:5173", extraHTTPHeaders: { ...sameSiteHeaders, Cookie: `${cookie!.name}=${cookie!.value}` } });
  expect((await thief.get("/api/accounts/accounts")).status()).toBe(200);
  await signOut(page);
  await expect(page.getByRole("heading", { name: /Entrar|Sign in/ })).toBeVisible();
  await expect.poll(async () => (await thief.get("/api/accounts/accounts")).status()).toBe(401);
  await thief.dispose();
});
