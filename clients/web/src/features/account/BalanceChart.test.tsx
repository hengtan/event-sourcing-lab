import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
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
const widthOf = (px: number) => vi.spyOn(Element.prototype, "getBoundingClientRect").mockReturnValue({ width: px, height: 300, x: 0, y: 0, top: 0, left: 0, right: px, bottom: 300, toJSON: () => ({}) });
afterEach(() => vi.restoreAllMocks());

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

describe("BalanceChart domain and tooltip", () => {
  const rise = [
    { kind: "account-opened", amount: 0, at: at(1) },
    { kind: "deposit", amount: 1300, at: at(2) },
    { kind: "deposit", amount: 1700, at: at(5) },
    { kind: "withdrawal", amount: -1000, at: at(8) },
  ];
  const ticks = (container: HTMLElement) => [...container.querySelectorAll("svg .chart-tick")].map((n) => n.textContent ?? "");

  it("o eixo vertical se ajusta aos dados em vez de gastar 40% do gráfico abaixo da menor linha, e não mostra o zero se ele não é necessário", () => {
    widthOf(900);
    const { container } = render(<BalanceChart history={buildHistory(rise, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    const values = ticks(container).filter((t) => /\d/.test(t)).map((t) => t.replace(/[^0-9]/g, ""));
    expect(values).not.toContain("0");
    expect(values.length).toBeGreaterThanOrEqual(3);
  });

  it("o eixo vertical escreve a moeda como símbolo pequeno e elevado, e o texto inteiro continua o mesmo", () => {
    widthOf(900);
    const { container } = render(<BalanceChart history={buildHistory(rise, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    const labels = [...container.querySelectorAll("svg .chart-tick")].filter((n) => n.querySelector(".chart-cu"));
    expect(labels.length).toBeGreaterThanOrEqual(3);
    for (const label of labels) {
      expect(label.querySelectorAll(".chart-cu")).toHaveLength(1);
      expect(label.querySelector(".chart-cu")).toHaveTextContent("US$");
      expect(label.querySelector(".chart-cu")).toHaveAttribute("dy", "-1.5");
      expect(label.textContent!.replace(/\s/g, " ")).toMatch(/^US\$ \d+(,\d)?( mil| mi)?$/);
    }
  });

  it("o zero aparece quando o saldo chega perto dele", () => {
    widthOf(900);
    const near = [{ kind: "account-opened", amount: 0, at: at(1) }, { kind: "deposit", amount: 3000, at: at(2) }, { kind: "withdrawal", amount: -2900, at: at(6) }];
    const { container } = render(<BalanceChart history={buildHistory(near, 30, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    expect(ticks(container).some((t) => /^\D*0$/.test(t.replace(/\s/g, " ")))).toBe(true);
  });

  it("o balão no desktop não cobre a linha do saldo ao lado do cursor", () => {
    widthOf(1000);
    const { container } = render(<BalanceChart history={buildHistory(rise, 30, now)} currency="USD" selected={1} onSelect={() => {}} label="Chart" />);
    const slider = screen.getByRole("slider");
    fireEvent.focus(slider);
    const tip = slider.querySelector<HTMLElement>(".chart-tip")!;
    const box = { left: parseFloat(tip.style.left), top: parseFloat(tip.style.top), width: 232, height: 90 };
    const path = container.querySelector(".chart-line")!.getAttribute("d")!;
    const points = [...path.matchAll(/[ML]([\d.]+),([\d.]+)/g)].map((m) => [Number(m[1]), Number(m[2])] as const);
    const covered = points.filter(([px, py]) => px >= box.left && px <= box.left + box.width && py >= box.top - 2 && py <= box.top + box.height + 2);
    expect(covered).toEqual([]);
  });

  it("no celular a área do balão é reservada desde o início, com uma dica, e o gráfico não pula ao tocar", () => {
    widthOf(390);
    const { container } = render(<BalanceChart history={buildHistory(rise, 30, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    const slider = screen.getByRole("slider");
    const idle = parseFloat(slider.style.height);
    expect(container.querySelector(".chart-hint")).toHaveTextContent("Toque ou arraste");
    fireEvent.pointerMove(slider, { clientX: 100 });
    expect(container.querySelector(".chart-hint")).toBeNull();
    expect(parseFloat(slider.style.height)).toBe(idle);
  });
});

describe("BalanceChart clusters and alignment", () => {
  const positions = (container: HTMLElement) => ({
    marks: [...container.querySelectorAll(".chart-cluster circle")].map((c) => Number(c.getAttribute("cx"))),
    bars: [...container.querySelectorAll(".bar-in, .bar-out")].map((r) => Number(r.getAttribute("x")) + Number(r.getAttribute("width")) / 2),
  });

  it("draws one marker for movements that land within the same few pixels, with a count", () => {
    widthOf(900);
    const { container } = render(<BalanceChart history={buildHistory(burst, 7, now)} currency="USD" selected={undefined} onSelect={() => {}} label="Chart" />);
    expect(container.querySelectorAll(".chart-cluster")).toHaveLength(2);
    expect(container.querySelector(".chart-count")).toHaveTextContent("7");
    const { marks } = positions(container);
    for (let i = 1; i < marks.length; i++) expect(marks[i]! - marks[i - 1]!).toBeGreaterThan(15);
  });

  it("on a phone the grouped marker is a plain dot, the count lives in the tooltip below the chart and the axis has three values", () => {
    widthOf(390);
    const { container } = render(<BalanceChart history={buildHistory(burst, 7, now)} currency="USD" selected={1} onSelect={() => {}} label="Chart" />);
    expect(container.querySelector(".chart-count")).toBeNull();
    expect(container.querySelectorAll(".chart-cluster")).toHaveLength(2);
    expect(container.querySelectorAll("svg .chart-grid, svg .chart-zero").length).toBeLessThanOrEqual(4);
    const slider = screen.getByRole("slider");
    fireEvent.focus(slider);
    const tip = slider.querySelector<HTMLElement>(".chart-tip")!;
    expect(tip).toHaveAttribute("data-below", "true");
    expect(tip.style.top).not.toBe("8px");
    expect(tip.textContent).toContain("7");
    expect(parseFloat(slider.style.height)).toBeGreaterThan(306 + 90);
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
    widthOf(900);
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
