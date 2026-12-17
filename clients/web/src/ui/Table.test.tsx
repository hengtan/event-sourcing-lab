import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { Table, type Column } from "./Table";

interface Row {
  id: string;
  name: string;
  currency: string;
  balance: string;
}

const columns: Column<Row>[] = [
  { key: "name", header: "Conta", cell: (r) => r.name },
  { key: "currency", header: "Moeda", cell: (r) => r.currency },
  { key: "trend", header: "Tendência", hideOnSmall: true, cell: () => "~" },
  { key: "balance", header: "Saldo", align: "end", cell: (r) => r.balance },
  { key: "actions", header: "Ações", srOnlyHeader: true, cell: () => <button type="button">Mais</button> },
];

const rows: Row[] = [
  { id: "a", name: "Conta corrente", currency: "BRL", balance: "R$ 10,00" },
  { id: "b", name: "Poupança", currency: "BRL", balance: "R$ 20,00" },
];

describe("Table on a phone", () => {
  it("gives every cell but the lead and the actions its header as a label, without changing the cell text", () => {
    render(<Table rows={rows} columns={columns} rowKey={(r) => r.id} label="Contas" />);
    const table = screen.getByRole("table", { name: "Contas" });
    const [lead, currency, trend, balance, actions] = within(within(table).getAllByRole("row")[1]!).getAllByRole("cell");

    expect(lead).toHaveClass("is-lead");
    expect(lead).not.toHaveAttribute("data-label");
    expect(currency).toHaveAttribute("data-label", "Moeda");
    expect(currency).toHaveTextContent(/^BRL$/);
    expect(trend).toHaveAttribute("data-label", "Tendência");
    expect(trend).toHaveClass("hide-sm");
    expect(balance).toHaveAttribute("data-label", "Saldo");
    expect(balance).toHaveClass("is-end");
    expect(actions).toHaveClass("is-tool");
    expect(actions).not.toHaveAttribute("data-label");
  });

  it("keeps the table, row, header and cell roles that a restacked layout would otherwise drop", () => {
    render(<Table rows={rows} columns={columns} rowKey={(r) => r.id} label="Contas" />);
    const table = screen.getByRole("table", { name: "Contas" });
    expect(table).toHaveClass("restack");
    expect(table).toHaveAttribute("role", "table");
    expect(within(table).getAllByRole("rowgroup")).toHaveLength(2);
    expect(within(table).getAllByRole("columnheader").map((h) => h.textContent)).toEqual(["Conta", "Moeda", "Tendência", "Saldo", "Ações"]);
    expect(within(table).getAllByRole("row")).toHaveLength(3);
    for (const row of within(table).getAllByRole("row").slice(1)) {
      expect(row).toHaveAttribute("role", "row");
      expect(within(row).getAllByRole("cell")).toHaveLength(5);
    }
  });
});
