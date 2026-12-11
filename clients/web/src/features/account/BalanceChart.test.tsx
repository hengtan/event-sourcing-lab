import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { buildHistory } from "../../lib/history";
import { ChartSummary } from "./ChartSummary";
import { BalanceChart } from "./BalanceChart";

const now = new Date(2026, 11, 10, 15, 0, 0);
const at = (day: number, hour = 12): string => new Date(2026, 11, day, hour).toISOString();
const lines = [
  { kind: "account-opened", amount: 0, at: at(4) },
  { kind: "deposit", amount: 1000, at: at(5) },
  { kind: "card-purchase", amount: -64.9, at: at(7) },
  { kind: "deposit", amount: 250, at: at(9) },
];
const money = (text: string) => text.replace(/\s/g, " ");

describe("BalanceChart", () => {
  it("shows a calm empty state when the period has no movement", () => {
    render(<BalanceChart history={buildHistory([], 30, now)} currency="BRL" selected={undefined} onSelect={() => {}} label="Gráfico" />);
    expect(screen.getByTestId("balance-chart-empty")).toHaveTextContent("Nenhuma movimentação neste período");
    expect(screen.queryByTestId("balance-chart")).not.toBeInTheDocument();
  });

  it("exposes one slider position per movement, with the balance after it as the value", () => {
    render(<BalanceChart history={buildHistory(lines, 30, now)} currency="BRL" selected={undefined} onSelect={() => {}} label="Gráfico" merchants={new Map([[2, "Corner Coffee"]])} />);
    const slider = screen.getByRole("slider", { name: "Gráfico" });
    expect(slider).toHaveAttribute("aria-valuemax", "2");
    expect(slider).toHaveAttribute("aria-valuenow", "2");
    expect(money(slider.getAttribute("aria-valuetext")!)).toContain("R$ 1.185,10");
    expect(slider.getAttribute("aria-valuetext")).toContain("Depósito");
  });

  it("moves between movements with the arrow keys and returns to live with End", () => {
    const onSelect = vi.fn();
    render(<BalanceChart history={buildHistory(lines, 30, now)} currency="BRL" selected={undefined} onSelect={onSelect} label="Gráfico" />);
    const slider = screen.getByRole("slider");
    fireEvent.keyDown(slider, { key: "ArrowLeft" });
    expect(onSelect).toHaveBeenLastCalledWith(2);
    fireEvent.keyDown(slider, { key: "Home" });
    expect(onSelect).toHaveBeenLastCalledWith(1);
    fireEvent.keyDown(slider, { key: "End" });
    expect(onSelect).toHaveBeenLastCalledWith(undefined);
  });

  it("shows the movement and the balance after it in the tooltip on keyboard focus", () => {
    render(<BalanceChart history={buildHistory(lines, 30, now)} currency="BRL" selected={2} onSelect={() => {}} label="Gráfico" merchants={new Map([[2, "Corner Coffee"]])} />);
    const slider = screen.getByRole("slider");
    expect(slider).toHaveAttribute("aria-valuenow", "1");
    fireEvent.focus(slider);
    const tip = slider.querySelector(".chart-tip")!;
    expect(money(tip.textContent!)).toContain("R$ 935,10");
    expect(money(tip.textContent!)).toContain("−R$ 64,90");
    expect(tip.textContent).toContain("Corner Coffee");
  });
});

describe("ChartSummary", () => {
  it("lists the real figures of the period", () => {
    render(<ChartSummary summary={buildHistory(lines, 30, now).summary} currency="BRL" />);
    const box = screen.getByTestId("chart-summary");
    const text = money(box.textContent!);
    expect(text).toContain("Saldo inicial");
    expect(text).toContain("R$ 0,00");
    expect(text).toContain("R$ 1.185,10");
    expect(text).toContain("+R$ 1.000,00");
    expect(text).toContain("−R$ 64,90");
    expect(text).toContain("Movimentações3");
  });

  it("says there was none instead of showing a signed zero", () => {
    render(<ChartSummary summary={buildHistory([{ kind: "deposit", amount: 10, at: at(9) }], 30, now).summary} currency="BRL" />);
    const text = money(screen.getByTestId("chart-summary").textContent!);
    expect(text).toContain("Nenhuma no período");
    expect(text).not.toContain("-R$");
  });
});
