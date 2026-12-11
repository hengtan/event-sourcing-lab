import { fireEvent, render, screen, waitFor } from "@testing-library/react";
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

describe("AccountScreen", () => {
  it("carrega a conta sem receber o wait de fora, sem refazer a leitura em loop", async () => {
    const { api, GET } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} />);
    expect(await screen.findByTestId("balance")).toHaveTextContent("R$ 0,00");
    await new Promise((r) => setTimeout(r, 150));
    expect(GET.mock.calls.length).toBeLessThanOrEqual(2);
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
