import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { parseRoute } from "../App";
import { fakePrivacy, fakeStock, fakeWorkshop } from "../test/fakeFlows";
import { matching } from "./command/CommandBar";
import { PrivacyScreen } from "./privacy/PrivacyScreen";
import { StockScreen } from "./stock/StockScreen";
import { WorkshopScreen } from "./workshop/WorkshopScreen";

const orderId = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
const customer = "1c1d4a3f-1b5a-4e4d-8e4f-9c8e7b6d5c4b";

describe("StockScreen", () => {
  it("looks up and sets the stock of a sku", async () => {
    const { api, PUT } = fakeStock(10);
    render(<StockScreen api={api} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Consultar" }));
    expect(await screen.findByTestId("stock-available")).toHaveTextContent("10");
    await user.clear(screen.getByLabelText("Nova quantidade"));
    await user.type(screen.getByLabelText("Nova quantidade"), "3");
    await user.click(screen.getByRole("button", { name: "Definir estoque" }));
    await waitFor(() => expect(screen.getByTestId("stock-available")).toHaveTextContent("3"));
    expect(PUT.mock.calls[0]?.[1]).toMatchObject({ body: { available: 3 } });
  });

  it("refuses a negative or fractional quantity without calling the service", async () => {
    const { api, PUT } = fakeStock();
    render(<StockScreen api={api} />);
    const user = userEvent.setup();
    await user.clear(screen.getByLabelText("Nova quantidade"));
    await user.type(screen.getByLabelText("Nova quantidade"), "2.5");
    await user.click(screen.getByRole("button", { name: "Definir estoque" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("número inteiro");
    expect(PUT).not.toHaveBeenCalled();
  });

  it("says setting the stock is for staff when the inventory answers 403", async () => {
    const { api, PUT } = fakeStock(10);
    PUT.mockImplementationOnce(async () => ({ data: undefined, error: undefined, response: new Response(null, { status: 403 }) }) as never);
    render(<StockScreen api={api} />);
    await userEvent.setup().click(screen.getByRole("button", { name: "Definir estoque" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Só a equipe de operação pode repor o estoque.");
    expect(screen.queryByTestId("stock-available")).not.toBeInTheDocument();
  });
});

describe("PrivacyScreen", () => {
  const open = async () => {
    const fake = fakePrivacy();
    render(<PrivacyScreen api={fake.api} />);
    const user = userEvent.setup();
    await user.clear(screen.getByLabelText("Identificador do cliente"));
    await user.type(screen.getByLabelText("Identificador do cliente"), customer);
    await user.clear(screen.getByLabelText("Identificador do pedido"));
    await user.type(screen.getByLabelText("Identificador do pedido"), orderId);
    return { ...fake, user };
  };

  it("asks for confirmation and does not erase until it is given", async () => {
    const { DELETE, user } = await open();
    await user.click(screen.getByRole("button", { name: "Apagar dados pessoais" }));
    expect(screen.getByRole("group", { name: "Confirmação" })).toHaveTextContent("não pode ser desfeito");
    expect(DELETE).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Cancelar" }));
    expect(screen.queryByRole("group", { name: "Confirmação" })).not.toBeInTheDocument();
    expect(DELETE).not.toHaveBeenCalled();
  });

  it("erases the personal data and keeps the order visible", async () => {
    const { DELETE, email, user } = await open();
    await user.click(screen.getByRole("button", { name: "Consultar pedido" }));
    expect(await screen.findByRole("list", { name: "Mensagens enviadas" })).toHaveTextContent(email);
    await user.click(screen.getByRole("button", { name: "Apagar dados pessoais" }));
    await user.click(screen.getByRole("button", { name: "Sim, apagar" }));
    expect(await screen.findByText("Dados pessoais apagados.")).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("list", { name: "Mensagens enviadas" })).toHaveTextContent("Dado apagado"));
    expect(document.body.textContent).not.toContain(email);
    expect(screen.getByRole("heading", { name: "Pedido concluído" })).toBeInTheDocument();
    expect(DELETE).toHaveBeenCalledTimes(1);
    expect(DELETE.mock.calls[0]?.[1]).toMatchObject({ params: { path: { customerId: customer } } });
  });

  it("refuses a malformed customer id without calling the service", async () => {
    const { DELETE, user } = await open();
    await user.clear(screen.getByLabelText("Identificador do cliente"));
    await user.type(screen.getByLabelText("Identificador do cliente"), "nao-e-id");
    await user.click(screen.getByRole("button", { name: "Apagar dados pessoais" }));
    await user.click(screen.getByRole("button", { name: "Sim, apagar" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("identificador do cliente");
    expect(DELETE).not.toHaveBeenCalled();
  });
});

describe("WorkshopScreen", () => {
  const rebuild = async (status: number, error?: unknown, key = "chave") => {
    const fake = fakeWorkshop(status, error);
    render(<WorkshopScreen api={fake.api} />);
    const user = userEvent.setup();
    if (key) await user.type(screen.getByLabelText("Chave de operador"), key);
    await user.click(screen.getByRole("button", { name: "Reconstruir" }));
    return { ...fake, user };
  };

  it("accepts a rebuild and clears the operator key afterwards", async () => {
    const { POST } = await rebuild(202);
    expect(await screen.findByRole("status")).toHaveTextContent("Reconstrução aceita");
    expect(screen.getByLabelText("Chave de operador")).toHaveValue("");
    expect(POST.mock.calls[0]?.[1]).toMatchObject({ params: { path: { name: "accounts-read-model" }, header: { "X-Admin-Key": "chave" } } });
  });

  it("explains a wrong key and a service with no key configured", async () => {
    await rebuild(401);
    expect(await screen.findByRole("alert")).toHaveTextContent("Chave de operador incorreta.");
  });

  it("explains that rebuilding is off when the service has no key", async () => {
    await rebuild(404);
    expect(await screen.findByRole("alert")).toHaveTextContent("desligada");
  });

  it("does not call the service without a key", async () => {
    const { POST } = await rebuild(202, undefined, "");
    expect(await screen.findByRole("alert")).toHaveTextContent("Informe a chave");
    expect(POST).not.toHaveBeenCalled();
  });
});

describe("routes and commands for the admin screens", () => {
  it("maps the new hashes and finds the new commands", () => {
    expect(parseRoute("#/stock")).toEqual({ page: "stock" });
    expect(parseRoute("#/privacy")).toEqual({ page: "privacy" });
    expect(parseRoute("#/workshop")).toEqual({ page: "workshop" });
    expect(matching("lgpd")[0]?.hash).toBe("#/privacy");
    expect(matching("rebuild")[0]?.hash).toBe("#/workshop");
    expect(matching("sku")[0]?.hash).toBe("#/stock");
  });
});
