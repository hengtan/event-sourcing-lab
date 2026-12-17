import { render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { fakeAccounts } from "../../test/fakeAccounts";
import { AccountPicker } from "./AccountPicker";

const id = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";

describe("AccountPicker on a phone", () => {
  it("keeps the currency of each account, labeled, instead of hiding the column", async () => {
    const { api } = fakeAccounts(id);
    render(<AccountPicker api={api} known={[]} onOpen={vi.fn()} onForget={vi.fn()} />);
    const table = await screen.findByRole("table", { name: "Contas neste aparelho" });
    const row = within(table).getAllByRole("row")[1]!;
    const cells = within(row).getAllByRole("cell");
    const currency = cells.find((c) => c.getAttribute("data-label") === "Moeda")!;
    expect(currency).toBeDefined();
    expect(currency).not.toHaveClass("hide-sm");
    expect(await within(currency).findByText("BRL")).toBeInTheDocument();
    expect(cells.find((c) => c.getAttribute("data-label") === "Saldo")).not.toHaveClass("hide-sm");
  });
});
