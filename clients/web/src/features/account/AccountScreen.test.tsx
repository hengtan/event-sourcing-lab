import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { fakeAccounts } from "../../test/fakeAccounts";
import { AccountScreen } from "./AccountScreen";
import { EventTimeline } from "./EventTimeline";

const id = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
const instant = () => Promise.resolve();
const money = (text: string) => text.replace(/\s/g, " ");

async function deposit(value: string) {
  const user = userEvent.setup();
  await user.type(screen.getByLabelText("Valor"), value);
  await user.click(screen.getByRole("button", { name: "Confirmar" }));
  return user;
}

describe("AccountScreen, visões do gráfico", () => {
  it("abre em Entradas e saídas e guarda o gráfico do razão atrás do seletor", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("150,00");
    await screen.findByText("Depósito");
    expect(await screen.findByTestId("cashflow-empty")).toHaveTextContent("saldo de abertura");
    await deposit("20,00");
    await waitFor(() => expect(screen.getAllByText("Depósito")).toHaveLength(2));
    expect(screen.getByRole("heading", { name: "Entradas e saídas" })).toBeInTheDocument();
    expect(await screen.findByTestId("cashflow")).toBeInTheDocument();
    expect(screen.queryByTestId("balance-chart")).not.toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Razão" }));
    expect(await screen.findByTestId("balance-chart")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Evolução do saldo" })).toBeInTheDocument();
    expect(screen.queryByTestId("cashflow")).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Fluxo" }));
    expect(await screen.findByTestId("cashflow")).toBeInTheDocument();
  });

  it("a conta recém-aberta mostra o estado vazio do fluxo e o Voltar no tempo continua disponível nas duas visões", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    expect(await screen.findByTestId("cashflow-empty")).toBeInTheDocument();
    await deposit("80,00");
    await screen.findByText("Depósito");
    expect(await screen.findByLabelText("Voltar no tempo")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Razão" }));
    expect(await screen.findByLabelText("Voltar no tempo")).toBeInTheDocument();
  });

  it("uma conta sem nenhum evento diz isso uma vez só, no cartão do fluxo, e a conta recém-aberta continua com a sua lista", async () => {
    const { api, GET } = fakeAccounts(id);
    const real = GET.getMockImplementation()!;
    GET.mockImplementation(async (path: string, init: { params: { query?: { at: string } } }) => (path.endsWith("/statement") ? { data: { accountId: id, balance: 0, lines: [] }, response: { status: 200, ok: true, headers: new Headers() } } : real(path, init)));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    expect(await screen.findByTestId("cashflow-empty")).toBeInTheDocument();
    expect(screen.queryByText("Nenhum evento ainda.")).not.toBeInTheDocument();
    expect(screen.queryByRole("tab", { name: "Movimentações" })).not.toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Detalhes" })).toBeInTheDocument();
  });

  it("a conta recém-aberta, que já tem a linha de abertura, mantém a lista de movimentações", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    expect(await screen.findByTestId("cashflow-empty")).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Movimentações" })).toBeInTheDocument();
  });

  it("lê a lista das contas do cliente para separar transferências entre elas", async () => {
    const { api, GET } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await waitFor(() => expect(GET.mock.calls.some(([path]) => path === "/accounts")).toBe(true));
  });
});

describe("AccountScreen", () => {
  it("carrega a conta sem receber o wait de fora, sem refazer a leitura em loop", async () => {
    const { api, GET } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} />);
    expect(await screen.findByTestId("balance")).toHaveTextContent("R$ 0,00");
    await new Promise((r) => setTimeout(r, 150));
    expect(GET.mock.calls.filter(([path]) => path !== "/accounts").length).toBeLessThanOrEqual(2);
  });

  it("shows the balance and the opening event", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    expect(await screen.findByTestId("balance")).toHaveTextContent("R$ 0,00");
    expect(screen.getByText("Conta aberta")).toBeInTheDocument();
  });

  it("updates the balance from the write response and extends the timeline", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("150,00");
    await waitFor(() => expect(money(screen.getByTestId("balance").textContent!)).toBe("R$ 150,00"));
    expect(await screen.findByText("Depósito")).toBeInTheDocument();
  });

  it("shows an outgoing movement with one minus sign, as the service reports it signed", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("100,00");
    await screen.findByText("Depósito");
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Sacar" }));
    await user.type(screen.getByLabelText("Valor"), "40,00");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    const row = (await screen.findByText("Saque")).closest("li")!;
    expect(money(row.querySelector(".amount")!.textContent!)).toBe("−R$ 40,00");
  });

  it("explains a refused withdrawal in plain words, not with the raw code", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Sacar" }));
    await user.type(screen.getByLabelText("Valor"), "999,00");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Saldo insuficiente para esta operação.");
    expect(screen.queryByText(/insufficient_funds/)).not.toBeInTheDocument();
  });

  it("tells the person the request was already received when the first answer was lost and the retry is a replay", async () => {
    const { api } = fakeAccounts(id, { loseNextResponse: true });
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    const user = await deposit("100,00");
    await screen.findByRole("alert");
    expect(screen.queryByText(/Já recebemos/)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    expect(await screen.findByText("Já recebemos este pedido antes. Nada foi repetido.")).toBeInTheDocument();
    await waitFor(() => expect(money(screen.getByTestId("balance").textContent!)).toBe("R$ 100,00"));
  });

  it("reuses the Idempotency-Key when the same intent is retried after a failure", async () => {
    const { api, keys } = fakeAccounts(id, { failNextWriteWith: { status: 500, title: "internal" } });
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    const user = await deposit("10,00");
    await screen.findByRole("alert");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    await waitFor(() => expect(keys.length).toBe(2));
    expect(keys[0]).toBe(keys[1]);
  });

  it("asks for a new key once the previous intent succeeded", async () => {
    const { api, keys } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    const user = await deposit("10,00");
    await waitFor(() => expect(keys.length).toBe(1));
    await waitFor(() => expect(screen.getByLabelText("Valor")).toHaveValue(""));
    await user.type(screen.getByLabelText("Valor"), "5,00");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    await waitFor(() => expect(keys.length).toBe(2));
    expect(keys[0]).not.toBe(keys[1]);
  });

  it("says Sincronizando while the projection lags, then Sincronizado", async () => {
    const { api } = fakeAccounts(id, { lag: 2 });
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("20,00");
    await waitFor(() => expect(screen.getByText("Sincronizado")).toBeInTheDocument());
    expect(screen.getByText("Depósito")).toBeInTheDocument();
  });

  it("goes back in time and shows what the server says was applied", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("100,00");
    await waitFor(() => expect(money(screen.getByTestId("balance").textContent!)).toBe("R$ 100,00"));
    await screen.findByLabelText("Voltar no tempo");
    const slider = screen.getByLabelText("Voltar no tempo");
    fireEvent.change(slider, { target: { value: "0" } });
    await waitFor(() => expect(screen.getByText("1 eventos aplicados")).toBeInTheDocument());
    expect(money(screen.getByTestId("balance").textContent!)).toBe("R$ 0,00");
    expect(screen.getByRole("button", { name: "Voltar para hoje" })).toBeInTheDocument();
  });

  it("tells the user when the service is unreachable", async () => {
    const { api } = fakeAccounts(id);
    (api.accounts.GET as unknown as { mockRejectedValue: (e: unknown) => void }).mockRejectedValue(new TypeError("fetch failed"));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Não conseguimos falar com o serviço");
  });
});

describe("AccountScreen, falhas de leitura", () => {
  const broken = { error: { title: "internal" }, response: { status: 500, ok: false, headers: new Headers() } };

  it("mostra a forma da tela enquanto carrega, com o aviso só para leitor de tela", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    const skeleton = screen.getByTestId("account-skeleton");
    expect(skeleton).toHaveAttribute("aria-busy", "true");
    expect(skeleton.querySelectorAll(".skeleton").length).toBeGreaterThan(8);
    expect(screen.getAllByRole("status")).toHaveLength(1);
    expect(await screen.findByTestId("balance")).toBeInTheDocument();
    expect(screen.queryByTestId("account-skeleton")).not.toBeInTheDocument();
  });

  it("se o extrato responde 500 e o razão 200, a página fica de pé com o saldo, o erro do extrato e um tentar de novo que só repete o extrato", async () => {
    const { api, GET } = fakeAccounts(id);
    const real = GET.getMockImplementation()!;
    let failing = true;
    GET.mockImplementation(async (path: string, init: { params: { query?: { at: string } } }) => (path.endsWith("/statement") && failing ? broken : real(path, init)));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    const failed = await screen.findByTestId("statement-failed");
    expect(failed).toHaveAttribute("role", "alert");
    expect(failed).toHaveTextContent("Não foi possível carregar o extrato");
    expect(screen.getByTestId("balance")).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 1, name: "Seu saldo" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Transferir" })).toBeInTheDocument();
    expect(screen.getByTestId("statement-down")).toHaveTextContent("Extrato indisponível");
    expect(screen.queryByText("Sincronizando")).not.toBeInTheDocument();
    expect(screen.queryByText("Não foi possível carregar")).not.toBeInTheDocument();
    expect(screen.queryByText("Nenhuma entrada ou saída ainda")).not.toBeInTheDocument();
    expect(screen.queryByText("Nenhum evento ainda.")).not.toBeInTheDocument();
    expect(screen.queryByTestId("cashflow-empty")).not.toBeInTheDocument();
    expect(screen.getAllByRole("alert")).toHaveLength(1);
    const ledgerCalls = () => GET.mock.calls.filter(([path]) => String(path).endsWith("/ledger")).length;
    const statementCalls = () => GET.mock.calls.filter(([path]) => String(path).endsWith("/statement")).length;
    const before = { ledger: ledgerCalls(), statement: statementCalls() };
    failing = false;
    await userEvent.setup().click(within(failed).getByRole("button", { name: "Tentar novamente" }));
    expect(await screen.findByTestId("cashflow-empty")).toBeInTheDocument();
    expect(screen.queryByTestId("statement-failed")).not.toBeInTheDocument();
    expect(screen.queryByTestId("statement-down")).not.toBeInTheDocument();
    expect(ledgerCalls()).toBe(before.ledger);
    expect(statementCalls()).toBe(before.statement + 1);
  });

  it("se o extrato falha de novo ao tentar, o erro continua e o vazio nunca aparece", async () => {
    const { api, GET } = fakeAccounts(id);
    const real = GET.getMockImplementation()!;
    GET.mockImplementation(async (path: string, init: { params: { query?: { at: string } } }) => (path.endsWith("/statement") ? broken : real(path, init)));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    const failed = await screen.findByTestId("statement-failed");
    await userEvent.setup().click(within(failed).getByRole("button", { name: "Tentar novamente" }));
    await waitFor(() => expect(within(screen.getByTestId("statement-failed")).getByRole("button", { name: "Tentar novamente" })).not.toBeDisabled());
    expect(screen.getByTestId("statement-failed")).toBeInTheDocument();
    expect(screen.queryByTestId("cashflow-empty")).not.toBeInTheDocument();
  });

  it("se o extrato falha numa releitura, os dados antigos ficam, o selo diz extrato indisponível em vez de sincronizando para sempre, e tentar de novo traz o extrato de volta", async () => {
    const { api, GET } = fakeAccounts(id);
    const real = GET.getMockImplementation()!;
    let failing = false;
    GET.mockImplementation(async (path: string, init: { params: { query?: { at: string } } }) => (path.endsWith("/statement") && failing ? broken : real(path, init)));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("150,00");
    await screen.findByText("Depósito");
    failing = true;
    await deposit("20,00");
    const stale = await screen.findByTestId("statement-stale");
    expect(stale).toHaveTextContent("Não foi possível atualizar o extrato");
    expect(screen.getByTestId("statement-down")).toHaveTextContent("Extrato indisponível");
    expect(screen.queryByText("Sincronizando")).not.toBeInTheDocument();
    expect(screen.queryByTestId("statement-failed")).not.toBeInTheDocument();
    expect(screen.getAllByText("Depósito")).toHaveLength(1);
    failing = false;
    await userEvent.setup().click(within(stale).getByRole("button", { name: "Tentar novamente" }));
    await waitFor(() => expect(screen.queryByTestId("statement-stale")).not.toBeInTheDocument());
    expect(screen.queryByTestId("statement-down")).not.toBeInTheDocument();
    await waitFor(() => expect(screen.getAllByText("Depósito")).toHaveLength(2));
  });

  it("se o razão falha, o cartão de tela cheia continua sendo o aviso certo", async () => {
    const { api, GET } = fakeAccounts(id);
    const real = GET.getMockImplementation()!;
    GET.mockImplementation(async (path: string, init: { params: { query?: { at: string } } }) => (path.endsWith("/ledger") ? broken : real(path, init)));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.queryByTestId("balance")).not.toBeInTheDocument();
  });

  it("se a lista de contas falha, o cartão mostra os números com um aviso curto e deixa tentar de novo", async () => {
    const { api, GET } = fakeAccounts(id);
    const real = GET.getMockImplementation()!;
    let failing = true;
    GET.mockImplementation(async (path: string, init: { params: { query?: { at: string } } }) => (path === "/accounts" && failing ? broken : real(path, init)));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await deposit("150,00");
    await waitFor(() => expect(screen.getAllByText("Depósito")).toHaveLength(1));
    await deposit("20,00");
    await waitFor(() => expect(screen.getAllByText("Depósito")).toHaveLength(2));
    const failed = await screen.findByTestId("cashflow-own-failed");
    expect(failed).toHaveTextContent("podem ser contadas como entrada ou saída");
    expect(screen.getByTestId("cashflow-in")).toBeInTheDocument();
    failing = false;
    await userEvent.setup().click(within(failed).getByRole("button", { name: "Tentar novamente" }));
    await waitFor(() => expect(screen.queryByTestId("cashflow-own-failed")).not.toBeInTheDocument());
    expect(screen.getByTestId("cashflow-in")).toBeInTheDocument();
  });

  it("não há faixa de 30 dias no topo em nenhuma das visões: o fluxo e o razão têm cada um a sua janela", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    const user = userEvent.setup();
    await deposit("150,00");
    await screen.findByText("Depósito");
    await user.type(screen.getByLabelText("Valor"), "20,00");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    await waitFor(() => expect(screen.getAllByText("Depósito")).toHaveLength(2));
    expect(screen.queryByRole("group", { name: "Resumo" })).not.toBeInTheDocument();
    expect(screen.queryByText(/Entradas, 30 dias/)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Razão" }));
    expect(screen.queryByText(/Entradas, 30 dias/)).not.toBeInTheDocument();
    expect(screen.queryByRole("group", { name: "Resumo" })).not.toBeInTheDocument();
  });
});

describe("EventTimeline", () => {
  const eventOf: Record<string, string> = { "account-opened": "AccountOpened", deposit: "MoneyDeposited", withdrawal: "MoneyWithdrawn", "card-purchase": "CardPurchaseAuthorized", "transfer-out": "MoneyTransferred" };
  const row = (n: number, kind: string, amount: number, at: string, extra: { merchant?: string; reference?: string; counterpartyAccountId?: string } = {}) => ({
    id: `acc:${n}`, kind, eventType: eventOf[kind]!, amount, at, reference: extra.reference ?? null, merchant: extra.merchant, counterpartyAccountId: extra.counterpartyAccountId,
  });
  const lines = [
    row(0, "account-opened", 0, "2026-12-01T12:00:00"),
    row(1, "deposit", 1000, "2026-12-01T12:05:00"),
    row(2, "card-purchase", -30, "2026-12-01T18:00:00", { merchant: "Padaria Central" }),
    row(3, "withdrawal", -200, "2026-12-02T09:00:00"),
  ];

  it("titles a transfer with the masked counterparty, and a received one with the sender", () => {
    render(<EventTimeline lines={[row(0, "account-opened", 0, "2026-12-01T12:00:00"), row(1, "transfer-out", -50, "2026-12-01T12:05:00", { reference: "t:debit", counterpartyAccountId: "b8959ea6-1007-4567-a274-1acfbf78f478" }), row(2, "deposit", 20, "2026-12-01T12:06:00", { reference: "t:credit", counterpartyAccountId: "b8959ea6-1007-4567-a274-1acfbf78bbe9" })]} />);
    expect(screen.getByText("Para •••• f478")).toBeInTheDocument();
    expect(screen.getByText("De •••• bbe9")).toBeInTheDocument();
  });

  it("falls back to the plain kind when the counterparty is unknown", () => {
    render(<EventTimeline lines={[row(0, "account-opened", 0, "2026-12-01T12:00:00"), row(1, "transfer-out", -50, "2026-12-01T12:05:00", { reference: "t:debit" })]} />);
    expect(screen.getByText("Transferência enviada")).toBeInTheDocument();
  });

  it("names the merchant as the title of a card purchase and keeps the kind as the subtitle", () => {
    render(<EventTimeline lines={lines} />);
    expect(screen.getByText("Padaria Central")).toBeInTheDocument();
    expect(screen.getByText(/^Compra no cartão/)).toBeInTheDocument();
    expect(screen.getByText("Depósito").textContent).toBe("Depósito");
  });

  it("marks inflows and outflows with a sign and a tone, so color is never the only signal", () => {
    render(<EventTimeline lines={lines} />);
    const deposit = screen.getByText("Depósito").closest("li")!;
    const purchase = screen.getByText("Padaria Central").closest("li")!;
    expect(deposit).toHaveAttribute("data-tone", "in");
    expect(deposit.querySelector(".amount")).toHaveTextContent(/^\+R\$/);
    expect(purchase).toHaveAttribute("data-tone", "out");
    expect(purchase.querySelector(".amount")).toHaveTextContent(/^−R\$/);
    expect(purchase.querySelector(".amount")!.textContent).not.toContain("−-");
  });

  it("summarizes the inflows and outflows and the balance at the end of each day, newest day first", () => {
    render(<EventTimeline lines={lines} />);
    const summary = screen.getByLabelText("Resumo do extrato");
    expect(summary).toHaveTextContent("+R$ 1.000,00");
    expect(summary).toHaveTextContent("−R$ 230,00");
    const days = screen.getAllByRole("heading", { level: 3 });
    expect(days).toHaveLength(2);
    expect(days[0]!.parentElement).toHaveTextContent("Saldo do dia R$ 770,00");
    expect(days[1]!.parentElement).toHaveTextContent("Saldo do dia R$ 970,00");
  });

  it("shows the running balance after each line, even when a filter hides the lines in between", async () => {
    render(<EventTimeline lines={lines} />);
    const rows = screen.getAllByRole("listitem").filter((li) => li.classList.contains("row-item"));
    const text = (r: Element): string => (r.querySelector(".balance")!.textContent ?? "").replace(/\s/g, " ");
    const balances = rows.map(text);
    expect(balances).toEqual(["Saldo R$ 770,00", "Saldo R$ 970,00", "Saldo R$ 1.000,00", "Saldo R$ 0,00"]);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Saídas" }));
    const out = screen.getAllByRole("listitem").filter((li) => li.classList.contains("row-item"));
    expect(out.map(text)).toEqual(["Saldo R$ 770,00", "Saldo R$ 970,00"]);
  });

  it("filters to inflows or outflows only", async () => {
    render(<EventTimeline lines={lines} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Entradas" }));
    expect(screen.getByText("Depósito")).toBeInTheDocument();
    expect(screen.queryByText("Padaria Central")).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Saídas" }));
    expect(screen.queryByText("Depósito")).not.toBeInTheDocument();
    expect(screen.getByText("Padaria Central")).toBeInTheDocument();
    expect(screen.getByText("Saque")).toBeInTheDocument();
  });

  it("shows a proper not-found state with a way back and no retry or balance heading", async () => {
    const { api } = fakeAccounts(id);
    (api.accounts as unknown as { GET: unknown }).GET = vi.fn(async () => ({ error: { title: "aggregate.not_found" }, response: { status: 404, ok: false, headers: new Headers() } }));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    const box = await screen.findByTestId("account-not-found");
    expect(screen.getByRole("heading", { level: 1, name: "Conta não encontrada" })).toBeInTheDocument();
    expect(box).toHaveTextContent("Esta conta não existe");
    expect(screen.getByRole("button", { name: "Voltar para as contas" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Tentar novamente" })).not.toBeInTheDocument();
    expect(screen.queryByText("Seu saldo")).not.toBeInTheDocument();
  });

  it("keeps the retry for errors that can pass, like an unreachable service", async () => {
    const { api } = fakeAccounts(id);
    (api.accounts as unknown as { GET: unknown }).GET = vi.fn(async () => {
      throw new TypeError("fetch failed");
    });
    render(<AccountScreen api={api} id={id} wait={instant} />);
    expect(await screen.findByRole("button", { name: "Tentar novamente" })).toBeInTheDocument();
    expect(screen.queryByTestId("account-not-found")).not.toBeInTheDocument();
  });
});
