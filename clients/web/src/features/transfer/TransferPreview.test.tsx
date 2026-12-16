import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { setLocale } from "../../lib/i18n";
import type { AccountsApi, TransfersApi } from "../../lib/lab";
import { TransferForm } from "./TransferForm";

const a = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
const b = "7d1e5a90-3c2b-4f6a-8e1d-2a9b4c6d9911";
const plain = (text: string | null) => (text ?? "").replace(/\s/g, " ");

function api(balances: Promise<void> = Promise.resolve()): TransfersApi & AccountsApi {
  const GET = vi.fn(async (path: string, init: { params: { path?: { id: string } } }) => {
    if (path === "/accounts") return { data: { accounts: [{ accountId: a }, { accountId: b }] }, response: new Response() };
    await balances;
    return { data: { accountId: init.params.path!.id, balance: init.params.path!.id === a ? 2857.7 : 1500, currency: "BRL", version: 3 }, response: new Response() };
  });
  return { accounts: { GET }, transfers: { GET: vi.fn(), POST: vi.fn() } } as unknown as TransfersApi & AccountsApi;
}

async function form(props: Partial<Parameters<typeof TransferForm>[0]> = {}, amountLabel = "Valor") {
  render(<TransferForm api={api()} known={[]} onStarted={vi.fn()} {...props} />);
  return { user: userEvent.setup(), amount: await screen.findByLabelText(amountLabel) };
}

describe("TransferForm, the amount shows its consequence", () => {
  it("shows only what is available until there is an amount", async () => {
    const { amount } = await form();
    expect(plain(amount.getAttribute("aria-describedby") && document.getElementById(amount.getAttribute("aria-describedby")!)!.textContent)).toBe("Disponível: R$ 2.857,70");
    expect(screen.queryByTestId("amount-after")).not.toBeInTheDocument();
    expect(screen.queryByTestId("amount-short")).not.toBeInTheDocument();
  });

  it("holds the place of its lines from the moment the account is chosen, before the balance arrives", async () => {
    let arrive = () => {};
    const { amount } = await form({ api: api(new Promise<void>((resolve) => { arrive = resolve; })) });
    const hint = screen.getByTestId("amount-hint");
    expect(hint).toBeEmptyDOMElement();
    expect(hint).toHaveClass("hint-lines");
    expect(hint.parentElement).toHaveAttribute("id", amount.getAttribute("aria-describedby"));
    arrive();
    await waitFor(() => expect(plain(hint.textContent)).toBe("Disponível: R$ 2.857,70"));
  });

  it("shows the balance after the transfer as the amount is typed, as part of the field's description", async () => {
    const { user, amount } = await form();
    await user.type(amount, "150,00");
    expect(plain(screen.getByTestId("amount-after").textContent)).toBe("Depois desta transferência: R$ 2.707,70");
    expect(amount).toHaveAccessibleDescription(/Depois desta transferência: R\$\s2\.707,70/);
    expect(screen.queryByTestId("amount-read-at")).not.toBeInTheDocument();
  });

  it("shows the same number the review shows for the source account", async () => {
    const { user, amount } = await form();
    await user.type(amount, "1.234,56");
    const preview = plain(screen.getByTestId("amount-after").textContent).replace("Depois desta transferência: ", "");
    await user.click(screen.getByRole("button", { name: "Revisar transferência" }));
    const review = await screen.findByRole("dialog", { name: "Revisar transferência" });
    const balances = within(review).getAllByText("Saldo depois").map((label) => plain(label.parentElement!.textContent).replace("Saldo depois", ""));
    expect(preview).toBe("R$ 1.623,14");
    expect(balances[0]).toBe(preview);
  });

  it("says how much is missing when the amount is more than the balance", async () => {
    const { user, amount } = await form();
    await user.type(amount, "3.000,00");
    expect(plain(screen.getByTestId("amount-short").textContent)).toBe("Faltam R$ 142,30 para este valor");
    expect(screen.queryByTestId("amount-after")).not.toBeInTheDocument();
  });

  it("goes to zero, not short, when the amount is the whole balance", async () => {
    const { user, amount } = await form();
    await user.type(amount, "2.857,70");
    expect(plain(screen.getByTestId("amount-after").textContent)).toBe("Depois desta transferência: R$ 0,00");
    expect(screen.queryByTestId("amount-short")).not.toBeInTheDocument();
  });

  it("drops the preview when the amount stops being a valid number", async () => {
    const { user, amount } = await form();
    await user.type(amount, "150,00");
    expect(screen.getByTestId("amount-after")).toBeInTheDocument();
    await user.type(amount, "x");
    expect(screen.queryByTestId("amount-after")).not.toBeInTheDocument();
  });

  it("says when the balance was read once that reading is more than a minute old", async () => {
    let clock = Date.now();
    const { user, amount } = await form({ now: () => clock });
    await user.type(amount, "1");
    expect(screen.queryByTestId("amount-read-at")).not.toBeInTheDocument();
    clock += 61_000;
    await user.type(amount, "5");
    expect(screen.getByTestId("amount-read-at")).toHaveTextContent(/^Saldo lido às \d{2}:\d{2}$/);
  });

  it("says it in English", async () => {
    setLocale("en");
    const { user, amount } = await form({}, "Amount");
    await user.type(amount, "150.00");
    expect(screen.getByTestId("amount-after")).toHaveTextContent("After this transfer: R$2,707.70");
    await user.clear(amount);
    await user.type(amount, "3,000.00");
    expect(screen.getByTestId("amount-short")).toHaveTextContent("R$142.30 short for this amount");
  });
});
