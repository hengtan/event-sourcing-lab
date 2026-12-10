import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { fakeOps, opsItem } from "../../test/fakeFlows";
import { deadline, span } from "./model";
import { OperationsScreen } from "./OperationsScreen";

const me = "ana@example.com";

describe("deadline and span", () => {
  it("speaks in minutes under two hours and hours from there", () => {
    expect(span(30_000)).toEqual({ unit: "minutes", n: 1 });
    expect(span(-90 * 60_000)).toEqual({ unit: "minutes", n: 90 });
    expect(span(119 * 60_000)).toEqual({ unit: "minutes", n: 119 });
    expect(span(3 * 3_600_000)).toEqual({ unit: "hours", n: 3 });
  });

  it("is on time before the due moment, late after it, and judged by the closing time once resolved", () => {
    const due = "2026-03-02T13:00:00.000Z";
    const at = (iso: string) => Date.parse(iso);
    expect(deadline({ status: "Open", dueAt: due }, at("2026-03-02T12:00:00.000Z")).tone).toBe("ok");
    expect(deadline({ status: "Open", dueAt: due }, at("2026-03-02T13:00:01.000Z")).tone).toBe("late");
    expect(deadline({ status: "Resolved", dueAt: due, resolvedAt: "2026-03-02T12:59:00.000Z" }, at("2030-01-01T00:00:00.000Z")).tone).toBe("closed");
    expect(deadline({ status: "Resolved", dueAt: due, resolvedAt: "2026-03-02T13:01:00.000Z" }, at("2030-01-01T00:00:00.000Z")).tone).toBe("closedLate");
  });
});

describe("OperationsScreen", () => {
  it("keeps everyone but the operations team out and asks the service for nothing", () => {
    const { api, GET } = fakeOps([opsItem({ subject: "p1" })]);
    render(<OperationsScreen api={api} staff={false} me={me} />);

    expect(screen.getByRole("status")).toHaveTextContent("equipe de operações");
    expect(GET).not.toHaveBeenCalled();
  });

  it("shows the counts, and what each item is in plain words, with its deadline", async () => {
    const { api } = fakeOps([
      opsItem({ subject: "a".repeat(32) }),
      opsItem({ subject: "b".repeat(32), kind: "dead_letter", overdue: true, dueAt: new Date(Date.now() - 90 * 60_000).toISOString() }),
    ]);
    render(<OperationsScreen api={api} staff me={me} />);

    const tiles = await screen.findByRole("region", { name: "Resumo da fila" });
    expect(within(tiles).getByText("Atrasados").previousElementSibling).toHaveTextContent("1");
    const list = screen.getByRole("list", { name: "Itens" });
    expect(within(list).getByText("O banco pagou, o nosso razão ainda retém o dinheiro")).toBeInTheDocument();
    expect(within(list).getByText("Uma mensagem desistiu e foi separada")).toBeInTheDocument();
    expect(within(list).getByText(/Vence em 3 h/)).toBeInTheDocument();
    expect(within(list).getByText(/Atrasado há 90 min/)).toBeInTheDocument();
  });

  it("compares with the bank in the tenant currency, says what it found and shows the new items", async () => {
    const { api, POST } = fakeOps([], [opsItem({ subject: "c".repeat(32), kind: "UnknownAtLedger" })]);
    render(<OperationsScreen api={api} staff me={me} />);
    const user = userEvent.setup();
    expect(await screen.findByText(/Nada por aqui/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Comparar com o banco" }));

    expect(await screen.findByText(/Comparadas 4 linhas do banco com 3 do nosso razão. 1 novos/)).toBeInTheDocument();
    expect(POST.mock.calls[0]?.[0]).toBe("/ops/reconciliations");
    expect(POST.mock.calls[0]?.[1]).toMatchObject({ body: { currency: "BRL" }, params: { header: { "Idempotency-Key": expect.any(String) } } });
    expect(await screen.findByText("O banco liquidou uma transferência que nunca pedimos")).toBeInTheDocument();
  });

  it("takes an item as the person signed in, in one click", async () => {
    const { api, POST } = fakeOps([opsItem({ subject: "p1" })]);
    render(<OperationsScreen api={api} staff me={me} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Assumir" }));

    expect(await screen.findByText(`Responsável: ${me}`)).toBeInTheDocument();
    expect(POST.mock.calls[0]?.[1]).toMatchObject({ body: { owner: me } });
    expect(screen.queryByRole("button", { name: "Assumir" })).not.toBeInTheDocument();
  });

  it("asks what was done before closing, refuses an empty answer in the user's words, and then closes", async () => {
    const { api, items } = fakeOps([opsItem({ subject: "p1", owner: me, status: "InProgress" })]);
    render(<OperationsScreen api={api} staff me={me} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Resolver" }));
    await user.click(screen.getByRole("button", { name: "Fechar item" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Diga o que foi feito antes de fechar o item.");
    expect(items[0]?.status).toBe("InProgress");

    await user.type(screen.getByLabelText("O que foi feito?"), "Pedi ao banco para reenviar o aviso.");
    await user.click(screen.getByRole("button", { name: "Fechar item" }));

    await waitFor(() => expect(items[0]?.status).toBe("Resolved"));
    expect(await screen.findByText("Resolução: Pedi ao banco para reenviar o aviso.")).toBeInTheDocument();
    expect(screen.getByText("Fechado no prazo")).toBeInTheDocument();
  });

  it("filters by status through the service and never offers to close something nobody owns", async () => {
    const { api, GET } = fakeOps([opsItem({ subject: "open" }), opsItem({ subject: "mine", owner: me, status: "InProgress" })]);
    render(<OperationsScreen api={api} staff me={me} />);
    const user = userEvent.setup();
    await screen.findAllByRole("listitem");
    expect(screen.queryAllByRole("button", { name: "Resolver" })).toHaveLength(1);

    await user.click(screen.getByRole("button", { name: "Em andamento" }));

    await waitFor(() => expect(screen.getAllByRole("listitem").filter((li) => li.className === "ops-item")).toHaveLength(1));
    expect(GET.mock.calls.some((c) => c[0] === "/ops/items" && JSON.stringify(c[1]).includes('"status":"InProgress"'))).toBe(true);
  });
});
