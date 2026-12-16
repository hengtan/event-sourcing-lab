import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { setLocale } from "../lib/i18n";
import { parseRoute } from "../App";
import {
  cancelledScene,
  compensatedHistory,
  completedHistory,
  completedScene,
  fakeLab,
  fakeOrders,
  fakeTransfers,
  pendingScene,
  transfer,
} from "../test/fakeFlows";
import { CommandBar, matching, resolveId } from "./command/CommandBar";
import { OrderForm } from "./order/OrderForm";
import { OrderRun } from "./order/OrderRun";
import { TransferForm } from "./transfer/TransferForm";
import { TransferRun } from "./transfer/TransferRun";

const instant = () => Promise.resolve();
const a = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
const b = "1c1d4a3f-1b5a-4e4d-8e4f-9c8e7b6d5c4b";

describe("TransferRun", () => {
  it("shows the saga advancing until it completes", async () => {
    const { api } = fakeTransfers([transfer("Running", ["debit-source:done"]), transfer("Completed", completedHistory)]);
    render(<TransferRun api={api} id="t-1" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Transferência concluída" })).toBeInTheDocument();
    const steps = screen.getByRole("list", { name: "Etapas da transferência" });
    expect(steps.textContent?.match(/Feito/g)).toHaveLength(3);
  });

  it("shows a compensated saga in plain words, without leaking the server detail", async () => {
    const reason = `Account '${a}' was not found.`;
    const { api } = fakeTransfers([transfer("Compensated", compensatedHistory, reason)]);
    render(<TransferRun api={api} id="t-1" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Transferência desfeita" })).toBeInTheDocument();
    expect(screen.getByText(/Falhou/)).toBeInTheDocument();
    expect(screen.getByText(/Desfeito, depois de feito/)).toBeInTheDocument();
    expect(screen.getByText("Uma das contas não existe.")).toBeInTheDocument();
    expect(document.body.textContent).not.toContain("was not found");
    expect(document.body.textContent).not.toContain(a);
  });

  it("renders the whole receipt from the server alone, with no draft in memory", async () => {
    const stamp = (entry: string, second: number) => ({ entry, at: `2026-12-10T16:04:${String(second).padStart(2, "0")}Z` });
    const { api } = fakeTransfers([
      transfer("Completed", completedHistory, null, "t-9", {
        fromAccountId: a, toAccountId: b, amount: 1250, startedAt: "2026-12-10T16:04:10Z",
        steps: [stamp("debit-source:done", 11), stamp("credit-destination:done", 11), stamp("notify-participants:done", 12), stamp("completed", 12)],
      }),
    ]);
    render(<TransferRun api={api} id="t-9" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Transferência concluída" })).toBeInTheDocument();
    expect(screen.getByTestId("transfer-amount").textContent).toMatch(/1\.250/);
    expect(screen.getAllByText(`•••• ${a.slice(-4)}`).length).toBeGreaterThan(0);
    expect(screen.getAllByText(`•••• ${b.slice(-4)}`).length).toBeGreaterThan(0);
    const steps = screen.getByRole("list", { name: "Etapas da transferência" });
    expect(steps.querySelectorAll("time")).toHaveLength(3);
    expect(screen.getByRole("button", { name: "Ver no extrato" })).toBeInTheDocument();
  });

  it("shows the receipt code with a copy button next to the operation id, in both languages", async () => {
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    const { api } = fakeTransfers([transfer("Completed", completedHistory, null, "t-9", { receiptCode: "TRF-8kQ2xzAb" })]);
    const { unmount } = render(<TransferRun api={api} id="t-9" wait={instant} />);
    expect(await screen.findByTestId("receipt-code")).toHaveTextContent("TRF-8kQ2xzAb");
    expect(screen.getByText("Código do comprovante")).toBeInTheDocument();
    expect(screen.getByTestId("operation-id")).toHaveTextContent("t-9");
    fireEvent.click(screen.getByRole("button", { name: "Copiar código do comprovante" }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith("TRF-8kQ2xzAb"));
    unmount();

    setLocale("en");
    try {
      render(<TransferRun api={api} id="t-9" wait={instant} />);
      expect(await screen.findByText("Receipt code")).toBeInTheDocument();
      expect(screen.getByRole("button", { name: "Copy receipt code" })).toBeInTheDocument();
    } finally {
      setLocale("pt-BR");
    }
  });

  it("leaves the receipt code out while the server has none", async () => {
    const { api } = fakeTransfers([transfer("Completed", completedHistory)]);
    render(<TransferRun api={api} id="t-1" wait={instant} />);
    expect(await screen.findByTestId("operation-id")).toHaveTextContent("t-1");
    expect(screen.queryByTestId("receipt-code")).toBeNull();
    expect(screen.queryByText("Código do comprovante")).toBeNull();
  });

  it("flags a saga that needs attention", async () => {
    const { api } = fakeTransfers([transfer("NeedsAttention", ["debit-source:done", "credit-destination:failed", "debit-source:failed"])]);
    render(<TransferRun api={api} id="t-1" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Precisa de atenção" })).toBeInTheDocument();
  });

  it("loads without a wait prop and does not re-read in a loop", async () => {
    const { api, GET } = fakeTransfers([transfer("Completed", completedHistory)]);
    render(<TransferRun api={api} id="t-1" />);
    expect(await screen.findByRole("heading", { name: "Transferência concluída" })).toBeInTheDocument();
    await act(() => new Promise((r) => setTimeout(r, 150)));
    expect(GET.mock.calls.length).toBe(1);
  });
});

describe("TransferForm", () => {
  const fill = async (from: string, to: string, value: string) => {
    const user = userEvent.setup();
    await user.clear(screen.getByLabelText("Conta de origem"));
    await user.type(screen.getByLabelText("Conta de origem"), from);
    await user.clear(screen.getByLabelText("Conta de destino"));
    await user.type(screen.getByLabelText("Conta de destino"), to);
    await user.type(screen.getByLabelText("Valor"), value);
    await user.click(screen.getByRole("button", { name: "Revisar transferência" }));
  };
  const confirm = async () => userEvent.setup().click(await screen.findByRole("button", { name: "Confirmar transferência" }));

  it("refuses the same account on both sides without calling the service", async () => {
    const { api, POST } = fakeTransfers([]);
    render(<TransferForm api={api} known={[]} onStarted={() => {}} />);
    await fill(a, a, "10,00");
    expect(await screen.findByRole("alert")).toHaveTextContent("Origem e destino precisam ser contas diferentes.");
    expect(POST).not.toHaveBeenCalled();
  });

  it("reuses the idempotency key when the same request is retried after a failure", async () => {
    const { api, keys } = fakeTransfers([], { failFirstPost: true });
    let started = "";
    render(<TransferForm api={api} known={[]} onStarted={(id) => (started = id)} />);
    await fill(a, b, "25,00");
    await confirm();
    expect(await screen.findByRole("alert")).toHaveTextContent("ainda está sendo processada");
    await confirm();
    await waitFor(() => expect(started).toBe("t-1"));
    expect(keys).toHaveLength(2);
    expect(keys[1]).toBe(keys[0]);
  });
});

describe("OrderRun", () => {
  it("lists who reacted to a completed order", async () => {
    const { api } = fakeOrders([completedScene]);
    render(<OrderRun api={api} id="o-1" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Pedido concluído" })).toBeInTheDocument();
    const list = screen.getByRole("list", { name: "Quem já reagiu" });
    expect(list).toHaveTextContent("Aprovado");
    expect(list).toHaveTextContent("NF-300468D7");
    expect(list).toHaveTextContent("1 mensagem enviada");
    expect(list).toHaveTextContent("Sem alerta registrado");
  });

  it("explains a cancelled order and says nothing was charged", async () => {
    const { api } = fakeOrders([cancelledScene]);
    render(<OrderRun api={api} id="o-1" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Pedido cancelado" })).toBeInTheDocument();
    expect(screen.getByText("Sem estoque de SKU-1. Nada foi cobrado.")).toBeInTheDocument();
    const list = screen.getByRole("list", { name: "Quem já reagiu" });
    expect(list).toHaveTextContent("Nada foi cobrado");
    expect(list).toHaveTextContent("Não se aplica");
  });

  it("fills in the reactions as the services answer", async () => {
    const { api } = fakeOrders([pendingScene, completedScene]);
    render(<OrderRun api={api} id="o-1" wait={instant} />);
    expect(await screen.findByRole("heading", { name: "Pedido concluído" })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("list", { name: "Quem já reagiu" })).toHaveTextContent("NF-300468D7"));
  });

  it("loads without a wait prop and does not re-read in a loop", async () => {
    const { api, ORDER } = fakeOrders([cancelledScene]);
    render(<OrderRun api={api} id="o-1" />);
    expect(await screen.findByRole("heading", { name: "Pedido cancelado" })).toBeInTheDocument();
    await act(() => new Promise((r) => setTimeout(r, 150)));
    expect(ORDER.mock.calls.length).toBe(1);
  });
});

describe("OrderForm", () => {
  it("places an order and restocks a sku", async () => {
    const { api, POST, PUT } = fakeOrders([pendingScene]);
    let started = "";
    render(<OrderForm api={api} onStarted={(id) => (started = id)} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Repor estoque (10)" }));
    expect(await screen.findByText("Estoque de SKU-DEMO: 10 unidades.")).toBeInTheDocument();
    expect(PUT).toHaveBeenCalledTimes(1);
    await user.click(screen.getByRole("button", { name: "Fazer o pedido" }));
    await waitFor(() => expect(started).toBe("o-1"));
    expect(POST).toHaveBeenCalledTimes(1);
  });

  it("says restocking is for staff when the inventory answers 403 to a customer", async () => {
    const { api, PUT } = fakeOrders([pendingScene]);
    PUT.mockImplementationOnce(async () => ({ data: undefined, error: undefined, response: new Response(null, { status: 403 }) }) as never);
    render(<OrderForm api={api} onStarted={() => {}} />);
    await userEvent.setup().click(screen.getByRole("button", { name: "Repor estoque (10)" }));
    expect(await screen.findByText("Só a equipe de operação pode repor o estoque.")).toBeInTheDocument();
    expect(screen.queryByText(/Estoque de SKU-DEMO/)).not.toBeInTheDocument();
  });

  it("refuses an invalid quantity without calling the service", async () => {
    const { api, POST } = fakeOrders([pendingScene]);
    render(<OrderForm api={api} onStarted={() => {}} />);
    const user = userEvent.setup();
    await user.clear(screen.getByLabelText("Quantidade"));
    await user.type(screen.getByLabelText("Quantidade"), "0");
    await user.click(screen.getByRole("button", { name: "Fazer o pedido" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("quantidade");
    expect(POST).not.toHaveBeenCalled();
  });
});

describe("CommandBar", () => {
  it("matches commands ignoring accents", () => {
    expect(matching("transferencia")[0]?.hash).toBe("#/transfers");
    expect(matching("pedido")[0]?.hash).toBe("#/orders");
    expect(matching("zzz")).toHaveLength(0);
  });

  it("finds out which service owns a pasted id", async () => {
    expect(await resolveId(fakeLab({ transfer: true }), a)).toBe(`#/transfers/${a}`);
    expect(await resolveId(fakeLab({ order: true }), a)).toBe(`#/orders/${a}`);
    expect(await resolveId(fakeLab({ account: true }), a)).toBe(`#/accounts/${a}`);
    expect(await resolveId(fakeLab({}), a)).toBeUndefined();
  });

  it("opens with the keyboard, navigates to the owner of a pasted id and closes", async () => {
    const hashes: string[] = [];
    render(<CommandBar api={fakeLab({ order: true })} navigate={(h) => hashes.push(h)} />);
    fireEvent.keyDown(window, { key: "k", metaKey: true });
    const input = await screen.findByLabelText("Comando ou identificador");
    expect(screen.getByRole("dialog", { name: "Comandos" })).toBeInTheDocument();
    const user = userEvent.setup();
    await user.type(input, `${a}{Enter}`);
    await waitFor(() => expect(hashes).toEqual([`#/orders/${a}`]));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("says so when no service knows the id, and closes on escape", async () => {
    render(<CommandBar api={fakeLab({})} navigate={() => {}} />);
    fireEvent.keyDown(window, { key: "k", ctrlKey: true });
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText("Comando ou identificador"), `${b}{Enter}`);
    expect(await screen.findByRole("alert")).toHaveTextContent("Não achamos esse identificador");
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
});

describe("parseRoute", () => {
  it("maps each hash to its page and ignores malformed ids", () => {
    expect(parseRoute("")).toEqual({ page: "home" });
    expect(parseRoute(`#/accounts/${a}`)).toEqual({ page: "account", id: a });
    expect(parseRoute("#/accounts/nao-e-id")).toEqual({ page: "home" });
    expect(parseRoute("#/transfers")).toEqual({ page: "transfers", id: undefined });
    expect(parseRoute(`#/transfers/${a}`)).toEqual({ page: "transfers", id: a });
    expect(parseRoute(`#/orders/${b}`)).toEqual({ page: "orders", id: b });
    expect(parseRoute("#/orders/xyz")).toEqual({ page: "orders", id: undefined });
  });
});
