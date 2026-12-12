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

const burst = [
  { kind: "account-opened", amount: 0, at: new Date(2026, 11, 10, 11, 0, 0).toISOString() },
  ...[500, 700, 1000, 2000, -800, -300, 150].map((amount, i) => ({ kind: amount > 0 ? "deposit" : "withdrawal", amount, at: new Date(2026, 11, 10, 11, 0, i + 1).toISOString() })),
  { kind: "deposit", amount: 40, at: new Date(2026, 11, 10, 14, 30).toISOString() },
];

describe("BalanceChart clusters and alignment", () => {
  const positions = (container: HTMLElement) => ({
    marks: [...container.querySelectorAll(".chart-cluster circle")].map((c) => Number(c.getAttribute("cx"))),
    bars: [...container.querySelectorAll(".bar-in, .bar-out")].map((r) => Number(r.getAttribute("x")) + Number(r.getAttribute("width")) / 2),
  });

  it("draws one marker for movements that land within the same few pixels, with a count", () => {
    const { container } = render(<BalanceChart history={buildHistory(burst, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    expect(container.querySelectorAll(".chart-cluster")).toHaveLength(2);
    expect(container.querySelector(".chart-count")).toHaveTextContent("7");
    const { marks } = positions(container);
    for (let i = 1; i < marks.length; i++) expect(marks[i]! - marks[i - 1]!).toBeGreaterThan(15);
  });

  it("puts the money in and out bars at exactly the x of the marker and the step of the same movements", () => {
    const { container } = render(<BalanceChart history={buildHistory(burst, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    const { marks, bars } = positions(container);
    expect(bars.length).toBeGreaterThan(0);
    const unique = [...new Set(bars)];
    for (const b of unique) expect(marks.some((m) => Math.abs(m - b) < 0.001)).toBe(true);
    const path = container.querySelector(".chart-line")!.getAttribute("d")!;
    const stepXs = [...path.matchAll(/[ML](-?[\d.]+),/g)].map((n) => Number(n[1]));
    for (const m of marks) expect(stepXs.some((sx) => Math.abs(sx - m) < 0.001)).toBe(true);
  });

  it("lists the movements of a cluster in the tooltip and counts them in the slider text", () => {
    render(<BalanceChart history={buildHistory(burst, 7, now)} currency="USD" selected={1} onSelect={() => {}} label="Chart" />);
    const slider = screen.getByRole("slider");
    expect(slider).toHaveAttribute("aria-valuemax", "1");
    expect(slider).toHaveAttribute("aria-valuenow", "0");
    expect(slider.getAttribute("aria-valuetext")).toContain("7");
    fireEvent.focus(slider);
    const tip = slider.querySelector(".chart-tip")!;
    expect(tip.querySelectorAll("li")).toHaveLength(6);
    expect(tip.textContent).toContain("2");
  });
});

describe("BalanceChart scales", () => {
  it("shows 99+ in a wider pill when a hundred or more movements fold into one", () => {
    const crowd = [{ kind: "account-opened", amount: 0, at: new Date(2026, 11, 10, 11, 0, 0).toISOString() }, ...Array.from({ length: 120 }, (_, i) => ({ kind: "deposit", amount: 10, at: new Date(2026, 11, 10, 11, 0, 1 + Math.floor(i / 60), i % 60).toISOString() }))];
    const { container } = render(<BalanceChart history={buildHistory(crowd, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    expect(container.querySelector(".chart-count")).toHaveTextContent("99+");
    expect(container.querySelector("rect.chart-mark")).not.toBeNull();
  });

  it("zooms the value axis when a large balance barely moves, instead of a flat line at the top", () => {
    const calm = [
      { kind: "deposit", amount: 5900, at: at(2) },
      { kind: "card-purchase", amount: -60, at: at(6) },
      { kind: "card-purchase", amount: -120, at: at(8) },
    ];
    const { container } = render(<BalanceChart history={buildHistory(calm, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    const ticks = [...container.querySelectorAll("svg .chart-tick")].map((n) => n.textContent ?? "");
    expect(ticks.some((t) => t.includes("0") && /^\$0$/.test(t))).toBe(false);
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
