import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Browser, type Page } from "@playwright/test";
import { fileURLToPath } from "node:url";
import { createServer, type ViteDevServer } from "vite";
import { CORRELATION, CURRENT, SAVINGS, TRANSFER, account, currentMovements, savingsMovements, stubConsole, transfer, type StubAccount, type StubOptions } from "./stubbed";

const DOCS = "/docs/";
const GUIDE = "https://example.com/guide/demo#users";
const GUIDE_PT = "https://example.com/guia/demo#usuarios";
const desktop = { width: 1440, height: 900 };
const phone = { width: 390, height: 844 };
const sizes = [["desktop", desktop], ["phone", phone]] as const;

const current = account(CURRENT, currentMovements);
const savings = account(SAVINGS, savingsMovements);
const accounts = [current, savings];
const plain = (text: string | null) => (text ?? "").replace(/\s/g, " ");

function offByOneCent(source: StubAccount): StubAccount {
  const copy = structuredClone(source);
  copy.entries[copy.entries.length - 1]!.postings[1]!.credit = 64.89;
  return copy;
}

async function open(page: Page, url: string, options: StubOptions) {
  await page.clock.setFixedTime(new Date("2026-12-09T12:00:00Z"));
  const stubbed = await stubConsole(page, options);
  await page.goto(url);
  return stubbed;
}

async function accessible(page: Page, label: string) {
  for (const scheme of ["light", "dark"] as const) {
    await page.emulateMedia({ colorScheme: scheme });
    await page.waitForTimeout(300);
    const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(result.violations.map((v) => `${label}, ${scheme}: ${v.id} at ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
  }
  await page.emulateMedia({ colorScheme: "light" });
}

const fitsTheWidth = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);

test.describe("the build that runs next to nothing else", () => {
  test("the brand leads back to the accounts and the exit says whose session ends", async ({ page }) => {
    await page.setViewportSize(desktop);
    const stubbed = await open(page, "/#/transfers", { accounts });
    await expect(page.getByRole("heading", { name: "Mover dinheiro entre contas" })).toBeVisible();
    await expect(page.getByTestId("docs-link")).toHaveCount(0);

    const brand = page.getByRole("link", { name: "Meridian, ir para Contas" });
    await expect(brand).toHaveAttribute("href", "#/");
    await brand.click();
    await expect(page.getByRole("heading", { name: "Suas contas" })).toBeVisible();
    await accessible(page, "home");

    const exit = page.getByRole("button", { name: "Sair de carla@example.com" });
    await expect(exit).toHaveText("Sair");
    const ended = page.waitForRequest((request) => request.method() === "DELETE" && request.url().endsWith("/bff/session"));
    await exit.click();
    await ended;
    await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
    await expect(page.getByTestId("demo-note")).toHaveCount(0);
    await expect(page.getByTestId("docs-link")).toHaveCount(0);
    await expect(page.locator(".auth-brand").getByRole("link")).toHaveCount(0);
    await accessible(page, "sign-in");
    expect(stubbed.unexpected).toEqual([]);
  });

  test("on a phone the brand and the exit sit in the menu sheet and the brand closes it", async ({ page }) => {
    await page.setViewportSize(phone);
    const stubbed = await open(page, "/#/transfers", { accounts });
    await page.getByRole("button", { name: "Menu" }).click();
    const sheet = page.getByRole("dialog", { name: "Menu" });
    await expect(sheet.getByRole("button", { name: "Sair de carla@example.com" })).toBeVisible();
    const target = await sheet.getByRole("link", { name: "Meridian, ir para Contas" }).boundingBox();
    expect(target!.height).toBeGreaterThanOrEqual(44);
    await accessible(page, "menu sheet");
    await sheet.getByRole("link", { name: "Meridian, ir para Contas" }).click();
    await expect(sheet).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Suas contas" })).toBeVisible();
    expect(await fitsTheWidth(page)).toBe(true);
    expect(stubbed.unexpected).toEqual([]);
  });
});

test.describe("the build published next to the documentation", () => {
  let server: ViteDevServer | undefined;
  let base = "";
  const names = ["VITE_LAB_DOCS_URL", "VITE_LAB_DEMO_GUIDE_URL", "VITE_LAB_DEMO_GUIDE_URL_PT"] as const;

  async function warm(browser: Browser) {
    const page = await browser.newPage();
    await stubConsole(page, { signedIn: false });
    for (let attempt = 0; attempt < 3; attempt++) {
      await page.goto(base);
      if (await page.locator(".auth-title").waitFor({ timeout: 40_000 }).then(() => true, () => false)) break;
    }
    await page.close();
  }

  test.beforeAll(async ({ browser }) => {
    test.setTimeout(180_000);
    const root = fileURLToPath(new URL("../", import.meta.url));
    process.env.VITE_LAB_DOCS_URL = DOCS;
    process.env.VITE_LAB_DEMO_GUIDE_URL = GUIDE;
    process.env.VITE_LAB_DEMO_GUIDE_URL_PT = GUIDE_PT;
    server = await createServer({ root, configFile: `${root}vite.config.ts`, cacheDir: `${root}node_modules/.vite-published`, logLevel: "error", server: { port: 0, strictPort: false, hmr: false } });
    await server.listen();
    const address = server.httpServer?.address();
    if (!address || typeof address === "string") throw new Error("the published build did not start");
    base = `http://localhost:${address.port}`;
    await warm(browser);
  });

  test.afterAll(async () => {
    await server?.close();
    for (const name of names) delete process.env[name];
  });

  for (const [device, viewport] of sizes) {
    test(`sign-in leads back to the documentation and explains the demo, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const stubbed = await open(page, base, { signedIn: false });
      await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();

      await expect(page.getByRole("link", { name: "Meridian, voltar para a documentação" })).toHaveAttribute("href", DOCS);
      const back = page.getByRole("link", { name: "Voltar para a documentação", exact: true });
      await expect(back).toHaveAttribute("href", DOCS);
      await expect(back).toBeVisible();

      const note = page.getByRole("complementary", { name: "Demonstração pública" });
      await expect(note).toContainText("O cadastro está fechado nesta demonstração.");
      const guide = note.getByRole("link", { name: "Ver os usuários de demonstração" });
      await expect(guide).toHaveAttribute("href", GUIDE_PT);
      await expect(guide).toHaveAttribute("target", "_blank");
      await expect(guide).toHaveAttribute("rel", "noopener noreferrer");
      expect(await page.content()).not.toMatch(/demo\.test/);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `sign-in ${device}`);

      await page.getByRole("button", { name: "Criar uma conta" }).click();
      const bank = page.getByRole("combobox", { name: "Banco" });
      await expect(bank).toContainText("Meridian Brasil");
      await expect(bank).toContainText("BRL");
      await expect(page.getByText("Cada banco funciona separado, com a própria moeda.")).toBeVisible();
      await expect(note).toBeVisible();
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `create account ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });
  }

  test("sign-in still fits a 360 px phone and speaks English with the English guide", async ({ page }) => {
    await page.setViewportSize({ width: 360, height: 760 });
    const stubbed = await open(page, base, { signedIn: false, locale: "en" });
    await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
    await expect(page.getByRole("link", { name: "Back to the documentation", exact: true })).toBeVisible();
    await expect(page.getByRole("complementary", { name: "Public demo" }).getByRole("link", { name: "See the demo users" })).toHaveAttribute("href", GUIDE);
    expect(await fitsTheWidth(page)).toBe(true);
    await accessible(page, "sign-in 360");
    expect(stubbed.unexpected).toEqual([]);
  });

  test("the sidebar foot links to the documentation, on the desktop and in the phone sheet", async ({ page }) => {
    await page.setViewportSize(desktop);
    const stubbed = await open(page, `${base}/#/`, { accounts });
    await expect(page.getByRole("heading", { name: "Suas contas" })).toBeVisible();
    const docs = page.getByRole("link", { name: "Documentação", exact: true });
    await expect(docs).toHaveAttribute("href", DOCS);
    await expect(page.getByRole("navigation", { name: "Principal" }).getByRole("link", { name: "Documentação" })).toHaveCount(0);
    await accessible(page, "home with documentation link");

    await page.setViewportSize(phone);
    await page.getByRole("button", { name: "Menu" }).click();
    const sheet = page.getByRole("dialog", { name: "Menu" });
    await expect(sheet.getByRole("link", { name: "Documentação", exact: true })).toBeVisible();
    expect((await sheet.getByRole("link", { name: "Documentação", exact: true }).boundingBox())!.height).toBeGreaterThanOrEqual(44);
    await accessible(page, "menu sheet with documentation link");
    expect(stubbed.unexpected).toEqual([]);
  });
});

test.describe("the saga log behind the step by step", () => {
  test("stays out of the way until engineering details are on", async ({ page }) => {
    await page.setViewportSize(desktop);
    const stubbed = await open(page, `/#/transfers/${TRANSFER}`, { accounts, transfers: [transfer("Compensated")] });
    await expect(page.getByRole("heading", { name: "Transferência desfeita" })).toBeVisible();
    await expect(page.getByRole("region", { name: "Passo a passo" })).toContainText("As etapas rodam uma de cada vez, e cada resultado fica registrado.");
    await expect(page.getByTestId("saga-log-open")).toHaveCount(0);
    await accessible(page, "transfer");
    expect(stubbed.unexpected).toEqual([]);
  });

  for (const [device, viewport] of sizes) {
    test(`lists every entry, the correlation id and the trace, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const failed = transfer("Compensated");
      const stubbed = await open(page, `/#/transfers/${TRANSFER}`, { accounts, engineering: true, transfers: [failed] });
      const opener = page.getByRole("button", { name: "Ver os 4 registros da saga" });
      await opener.click();

      const log = page.getByRole("dialog", { name: "Registro da saga" });
      await expect(log).toContainText("O registro que a saga gravou, na ordem em que aconteceu.");
      await expect(log.getByTestId("saga-log-entry")).toHaveText(failed.history);
      await expect(log.getByRole("listitem").nth(1)).toContainText("Creditar o destino: falhou");
      await expect(log.getByRole("listitem").nth(2)).toContainText("Debitar a origem: desfeito");
      await expect(log.getByTestId("saga-log-correlation")).toHaveText(CORRELATION);
      const trace = log.getByRole("link", { name: "Abrir este rastro no Jaeger" });
      expect(await trace.getAttribute("href")).toContain(CORRELATION);
      expect(await log.evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
      await accessible(page, `saga log ${device}`);

      await page.keyboard.press("Escape");
      await expect(log).toHaveCount(0);
      await expect(opener).toBeFocused();
      expect(stubbed.unexpected).toEqual([]);
    });
  }
});

test.describe("the balance check on each journal entry", () => {
  for (const [device, viewport] of sizes) {
    test(`stamps an entry that closes and counts them in the details, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const stubbed = await open(page, `/#/accounts/${CURRENT}`, { accounts, engineering: true });
      await page.locator("button.tx").first().click();
      const drawer = page.getByTestId("line-drawer");
      await expect(drawer.getByRole("region", { name: "Prova técnica" })).toContainText("A conferência é refeita aqui no navegador, sobre essas mesmas partidas.");
      await expect(drawer.getByTestId("journal-stamp")).toHaveText("Fecha");
      await expect(drawer.getByTestId("journal-problem")).toHaveCount(0);
      await drawer.getByTestId("journal-stamp").scrollIntoViewIfNeeded();
      await accessible(page, `drawer ${device}`);
      await page.keyboard.press("Escape");

      await page.getByRole("tab", { name: "Detalhes" }).click();
      await expect(page.getByTestId("journal-tally")).toHaveText("7 de 7 lançamentos fecham");
      await page.getByTestId("journal-tally").scrollIntoViewIfNeeded();
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `details ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test(`names the problem of an entry that does not close, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const stubbed = await open(page, `/#/accounts/${CURRENT}`, { accounts: [offByOneCent(current), savings], engineering: true });
      await page.locator("button.tx").first().click();
      const drawer = page.getByTestId("line-drawer");
      await expect(drawer.getByTestId("journal-stamp")).toHaveText("Não confere");
      expect(plain(await drawer.getByTestId("journal-problem").textContent())).toBe("Débitos e créditos diferem em R$ 0,01.");
      await drawer.getByTestId("journal-problem").scrollIntoViewIfNeeded();
      await accessible(page, `drawer with a problem ${device}`);
      await page.keyboard.press("Escape");

      await page.locator("button.tx").nth(1).click();
      await expect(drawer.getByTestId("journal-stamp")).toHaveText("Fecha");
      await page.keyboard.press("Escape");

      await page.getByRole("tab", { name: "Detalhes" }).click();
      const tally = page.getByTestId("journal-tally");
      await expect(tally).toContainText("6 de 7 lançamentos fecham");
      await expect(tally).toContainText("O primeiro que não confere é a versão 7 do fluxo.");
      await tally.scrollIntoViewIfNeeded();
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `details with a problem ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });
  }

  test("shows neither the stamp nor the count, and reads no journal, without engineering details", async ({ page }) => {
    await page.setViewportSize(desktop);
    let journalReads = 0;
    const stubbed = await open(page, `/#/accounts/${CURRENT}`, { accounts: [offByOneCent(current), savings] });
    page.on("request", (request) => {
      if (request.url().endsWith("/journal")) journalReads++;
    });
    await page.locator("button.tx").first().click();
    await expect(page.getByTestId("line-drawer")).toBeVisible();
    await expect(page.getByTestId("journal-stamp")).toHaveCount(0);
    await page.keyboard.press("Escape");
    await page.getByRole("tab", { name: "Detalhes" }).click();
    await expect(page.getByText("Eventos registrados")).toBeVisible();
    await expect(page.getByTestId("journal-tally")).toHaveCount(0);
    expect(journalReads).toBe(0);
    expect(stubbed.unexpected).toEqual([]);
  });
});

test.describe("one line on what each technical panel shows", () => {
  for (const [device, viewport] of sizes) {
    test(`the reconciliation says where the sum is redone, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const stubbed = await open(page, `/#/accounts/${CURRENT}`, { accounts });
      await page.getByTestId("cashflow-rec").locator("summary").click();
      await expect(page.getByTestId("cashflow-rec-lead")).toHaveText("Esta soma é refeita no navegador a partir das linhas do extrato e comparada com o saldo que a conta informa.");
      await expect(page.getByTestId("cashflow-rec-state")).toContainText("Confere com o saldo da conta.");
      await page.getByTestId("cashflow-rec-state").scrollIntoViewIfNeeded();
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `reconciliation ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });
  }
});

test.describe("the amount shows its consequence", () => {
  for (const [device, viewport] of sizes) {
    test(`previews the balance after the transfer with the review's own number, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const stubbed = await open(page, "/#/transfers", { accounts });
      const amount = page.getByLabel("Valor");
      await expect(amount).toBeVisible();
      await expect(page.getByTestId("amount-after")).toHaveCount(0);
      const button = page.getByRole("button", { name: "Revisar transferência" });
      const before = await button.boundingBox();

      await amount.fill("150,00");
      expect(plain(await page.getByTestId("amount-after").textContent())).toBe("Depois desta transferência: R$ 2.707,70");
      expect((await button.boundingBox())!.y).toBe(before!.y);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `transfer form ${device}`);

      await button.click();
      const review = page.getByRole("dialog", { name: "Revisar transferência" });
      expect(plain(await review.locator(".rt-r").first().textContent())).toBe("Saldo depoisR$ 2.707,70");
      await page.keyboard.press("Escape");

      await amount.fill("3.000,00");
      expect(plain(await page.getByTestId("amount-short").textContent())).toBe("Faltam R$ 142,30 para este valor");
      await expect(page.getByTestId("amount-after")).toHaveCount(0);
      await accessible(page, `transfer form short ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test(`the review button stays where it is from the first paint to a reading gone old, ${device}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      let arrive = () => {};
      const held = new Promise<void>((resolve) => { arrive = resolve; });
      const stubbed = await open(page, "/#/transfers", { accounts });
      await page.route(/\/api\/accounts\/accounts\/[0-9a-f-]{36}\/ledger$/, async (route) => {
        await held;
        await route.fallback();
      });
      await page.reload();
      const amount = page.getByLabel("Valor");
      const button = page.getByRole("button", { name: "Revisar transferência" });
      const hint = page.getByTestId("amount-hint");
      await expect(page.getByRole("combobox", { name: "Conta de origem" })).toBeVisible();
      await expect(hint).toBeEmpty();
      const before = await button.boundingBox();

      arrive();
      await expect(hint).toContainText("Disponível: R$ 2.857,70");
      expect((await button.boundingBox())!.y).toBe(before!.y);

      await page.clock.setFixedTime(new Date("2026-12-09T12:02:00Z"));
      await amount.fill("150,00");
      await expect(page.getByTestId("amount-read-at")).toHaveText(/^Saldo lido às \d{2}:\d{2}$/);
      await expect(hint.locator(":scope > span")).toHaveCount(3);
      expect((await button.boundingBox())!.y).toBe(before!.y);

      await amount.fill("3.000,00");
      await expect(page.getByTestId("amount-short")).toBeVisible();
      await expect(hint.locator(":scope > span")).toHaveCount(3);
      expect((await button.boundingBox())!.y).toBe(before!.y);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `transfer form old reading ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });
  }
});
