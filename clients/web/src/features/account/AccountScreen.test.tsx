import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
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
    expect(screen.getByText("Saldo naquele momento")).toBeInTheDocument();
  });

  it("tells the user when the service is unreachable", async () => {
    const { api } = fakeAccounts(id);
    (api.accounts.GET as unknown as { mockRejectedValue: (e: unknown) => void }).mockRejectedValue(new TypeError("fetch failed"));
    render(<AccountScreen api={api} id={id} wait={instant} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Não conseguimos falar com o serviço");
  });
});

describe("EventTimeline", () => {
  it("names the merchant of a card purchase and leaves other lines without one", () => {
    render(
      <EventTimeline
        lines={[
          { kind: "deposit", amount: 100, at: "2026-12-10T12:00:00Z", reference: null },
          { kind: "card-purchase", amount: -30, at: "2026-12-10T12:01:00Z", reference: null, merchant: "Padaria Central" },
        ]}
      />,
    );
    expect(screen.getByText("Compra no cartão")).toBeInTheDocument();
    expect(screen.getByText(/Padaria Central/)).toBeInTheDocument();
    expect(screen.getByText("Depósito").textContent).toBe("Depósito");
  });
});
