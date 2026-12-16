import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { setLocale } from "../../lib/i18n";
import { CashflowCard } from "./CashflowCard";
import type { Line } from "./model";

const now = new Date("2026-12-12T17:00:00Z");
const mine = "aaaaaaaa-0000-4000-8000-000000000001";
const plain = (text: string) => text.replace(/\s/g, " ");
let n = 0;
const line = (at: string, amount: number, extra: Partial<Line> = {}): Line => ({ id: `l${n++}`, kind: amount >= 0 ? "deposit" : "withdrawal", eventType: "x", amount, at, reference: null, ...extra });
const lines: Line[] = [
  line("2026-10-12T09:00:00Z", 0, { kind: "account-opened" }),
  line("2026-10-12T09:30:00Z", 1000, { reference: "Transfer from Bank" }),
  line("2026-10-13T10:00:00Z", 2335.15),
  line("2026-10-14T10:00:00Z", -427.1, { kind: "card-purchase" }),
  line("2026-10-20T10:00:00Z", 100),
  line("2026-10-21T10:00:00Z", -300, { kind: "transfer-out", reference: "seed:1:debit", counterpartyAccountId: mine }),
  line("2026-12-08T10:00:00Z", 10),
  line("2026-12-09T10:00:00Z", -20),
];
const balance = 1000 + 2335.15 - 427.1 + 100 - 300 + 10 - 20;
const ui = (props: Partial<Parameters<typeof CashflowCard>[0]> = {}) => <CashflowCard lines={lines} currency="BRL" balance={balance} ownAccountIds={new Set([mine])} now={now} {...props} />;

const widthOf = (px: number) => vi.spyOn(Element.prototype, "getBoundingClientRect").mockReturnValue({ width: px, height: 300, x: 0, y: 0, top: 0, left: 0, right: px, bottom: 300, toJSON: () => ({}) });

beforeEach(() => {
  widthOf(1000);
});
afterEach(() => vi.restoreAllMocks());

describe("CashflowCard", () => {
  it("mostra entradas, saídas e líquido só de dinheiro que veio de fora ou foi para fora", () => {
    render(ui());
    expect(plain(screen.getByTestId("cashflow-in").textContent!)).toBe("R$ 2.445,15");
    expect(plain(screen.getByTestId("cashflow-out").textContent!)).toBe("R$ 447,10");
    expect(plain(screen.getByTestId("cashflow-net").textContent!)).toBe("+R$ 1.998,05");
    expect(screen.getByTestId("cashflow-state")).toHaveTextContent("Sobrou");
  });

  it("explica em texto a regra de entrada e saída e o que fica de fora", () => {
    render(ui());
    const help = screen.getByTestId("cashflow-help");
    expect(help).toHaveTextContent("só dinheiro que veio de fora");
    expect(help).toHaveTextContent("só dinheiro que foi para fora");
    expect(help).toHaveTextContent("Transferências entre as suas próprias contas");
  });

  it("escreve o símbolo da moeda sempre pequeno, nunca como texto solto", () => {
    render(ui());
    const kpis = screen.getByTestId("cashflow-kpis");
    expect(kpis.querySelectorAll(".cu").length).toBe(3);
    expect(within(kpis).getByTestId("cashflow-in").querySelector(".cu")).toHaveTextContent("R$");
    expect(screen.getByTestId("cashflow-bubble").querySelectorAll(".cu").length).toBe(3);
  });

  it("começa na última semana completa com movimento e muda de semana pelas setas, anunciando em aria-valuetext", async () => {
    render(ui());
    const chart = screen.getByTestId("cashflow-chart");
    expect(chart).toHaveAttribute("role", "slider");
    expect(chart).toHaveAttribute("aria-valuenow", "2");
    expect(chart).toHaveAttribute("aria-valuemax", "9");
    expect(screen.queryByTestId("cashflow-live")).toBeNull();
    const valueText = () => chart.getAttribute("aria-valuetext") ?? "";
    expect(valueText()).toContain("19 a 25 out: entradas");
    chart.focus();
    fireEvent.keyDown(chart, { key: "ArrowLeft" });
    expect(valueText()).toContain("12 a 18 out");
    expect(valueText()).not.toContain("parcial");
    fireEvent.keyDown(chart, { key: "ArrowLeft" });
    expect(valueText()).toContain("12 a 18 out");
    fireEvent.keyDown(chart, { key: "End" });
    expect(valueText()).toContain("7 até 12 dez");
    expect(valueText()).toContain("parcial");
    fireEvent.keyDown(chart, { key: "Home" });
    expect(valueText()).toContain("12 a 18 out");
    fireEvent.keyDown(chart, { key: "ArrowRight" });
    expect(valueText()).toContain("19 a 25 out");
    expect(screen.getByTestId("cashflow-bubble-title")).toHaveTextContent("19 a 25 out");
  });

  it("dá uma tabela com todas as semanas e marca a escolhida", () => {
    render(ui());
    const table = screen.getByTestId("cashflow-table");
    const rows = within(table).getAllByRole("row");
    expect(rows.length).toBe(1 + 9);
    expect(within(table).getByRole("row", { name: /19 a 25 out/ })).toHaveAttribute("aria-current", "true");
    expect(plain(within(table).getByRole("row", { name: /19 a 25 out/ }).textContent!)).toContain("R$ 100,00");
  });

  it("troca entre semana e mês, e volta", async () => {
    const user = userEvent.setup();
    render(ui());
    expect(screen.getByRole("button", { name: "Semana" })).toHaveAttribute("aria-pressed", "true");
    await user.click(screen.getByRole("button", { name: "Mês" }));
    expect(screen.getByRole("button", { name: "Mês" })).toHaveAttribute("aria-pressed", "true");
    expect(within(screen.getByTestId("cashflow-table")).getAllByRole("row").length).toBe(1 + 3);
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("Dezembro de 2026, parcial"));
    await user.click(screen.getByRole("button", { name: "Semana" }));
    expect(within(screen.getByTestId("cashflow-table")).getAllByRole("row").length).toBe(1 + 9);
  });

  it("os botões de 44px avançam e voltam a semana", async () => {
    const user = userEvent.setup();
    render(ui());
    await user.click(screen.getByRole("button", { name: "Semana seguinte" }));
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("26 out a 1 nov"));
    await user.click(screen.getByRole("button", { name: "Semana anterior" }));
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("19 a 25 out"));
  });

  it("tocar em qualquer ponto do gráfico escolhe a semana mais próxima do dedo", () => {
    render(ui());
    const chart = screen.getByTestId("cashflow-chart");
    const col = (i: number) => {
      const rect = screen.getByTestId(`cashflow-col-${i}`);
      return Number(rect.getAttribute("x")) + Number(rect.getAttribute("width")) / 2;
    };
    fireEvent.pointerDown(chart, { clientX: col(0) });
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("12 a 18 out"));
    fireEvent.pointerDown(chart, { clientX: col(4) + 3 });
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("9 a 15 nov"));
    fireEvent.pointerDown(chart, { clientX: 5 });
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("12 a 18 out"));
    fireEvent.pointerDown(chart, { clientX: 5000 });
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("7 até 12 dez"));
  });

  it("semana parcial: linha pontilhada e triângulo vazado", () => {
    const { container } = render(ui());
    expect(container.querySelectorAll("[data-partial='true']").length).toBeGreaterThan(0);
    expect(container.querySelectorAll(".cf-net-partial").length).toBe(1);
    expect(container.querySelectorAll(".cf-net").length).toBe(9);
  });

  it("desenha linhas retas entre os pontos, sem curva", () => {
    const { container } = render(ui());
    const d = [...container.querySelectorAll(".cf-line-in, .cf-line-out, .cf-line-in-partial, .cf-line-out-partial")].map((p) => p.getAttribute("d")!);
    expect(d.length).toBeGreaterThan(0);
    for (const path of d) expect(path).not.toMatch(/[CcQqSsTtAa]/);
  });

  it("o rótulo da semana escolhida existe e está em negrito, em qualquer semana", () => {
    const { container } = render(ui());
    const chart = screen.getByTestId("cashflow-chart");
    for (const key of ["Home", "ArrowRight", "ArrowRight", "End"]) {
      fireEvent.keyDown(chart, { key });
      expect(container.querySelectorAll(".cf-xlab[data-selected='true']").length).toBe(1);
    }
  });

  it("conciliação: confere com o saldo da conta", () => {
    render(ui());
    expect(screen.getByTestId("cashflow-rec-state")).toHaveTextContent("Confere com o saldo da conta.");
    expect(screen.getByTestId("cashflow-rec")).toHaveTextContent("Entre as suas contas");
  });

  it("conciliação: abre dizendo onde a soma é refeita e com o que é comparada", () => {
    render(ui());
    expect(screen.getByTestId("cashflow-rec-lead")).toHaveTextContent("Esta soma é refeita no navegador a partir das linhas do extrato e comparada com o saldo que a conta informa.");
    const body = screen.getByTestId("cashflow-rec").querySelector(".cf-rec-body")!;
    expect(body.firstElementChild).toBe(screen.getByTestId("cashflow-rec-lead"));
  });

  it("conciliação: avisa quando o extrato ainda não bate com o saldo", () => {
    render(ui({ balance: balance + 1 }));
    expect(screen.getByTestId("cashflow-rec-state")).toHaveTextContent("Ainda não confere");
  });

  it("enquanto a lista de contas não chega, os números aparecem como provisórios, com o aviso de que estão atualizando", async () => {
    const { rerender } = render(ui({ ownAccountIds: undefined }));
    expect(screen.getByTestId("cashflow")).toHaveAttribute("data-provisional", "true");
    expect(screen.getByTestId("cashflow")).not.toHaveAttribute("aria-busy");
    expect(screen.getByTestId("cashflow-updating")).toHaveTextContent("Atualizando");
    expect(screen.getByTestId("cashflow-updating")).toHaveAttribute("aria-hidden", "true");
    const live = screen.getByTestId("cashflow-updating-live");
    expect(live).toHaveAttribute("role", "status");
    expect(live).toBeEmptyDOMElement();
    await waitFor(() => expect(live).toHaveTextContent("Os valores podem mudar"));
    expect(plain(screen.getByTestId("cashflow-out").textContent!)).toBe("R$ 747,10");
    rerender(ui());
    expect(screen.getByTestId("cashflow")).not.toHaveAttribute("data-provisional");
    expect(screen.queryByTestId("cashflow-updating")).not.toBeInTheDocument();
    expect(screen.getByTestId("cashflow-updating-live")).toBeInTheDocument();
    await waitFor(() => expect(screen.getByTestId("cashflow-updating-live")).toBeEmptyDOMElement());
    expect(plain(screen.getByTestId("cashflow-out").textContent!)).toBe("R$ 447,10");
  });

  it("se a lista de contas falha, os números ficam com um aviso curto e o tentar de novo", async () => {
    const retry = vi.fn();
    render(ui({ ownAccountIds: undefined, ownFailed: true, onRetryOwn: retry }));
    const notice = screen.getByTestId("cashflow-own-failed");
    expect(notice).toHaveTextContent("transferências entre as suas próprias contas podem ser contadas como entrada ou saída");
    expect(notice.textContent!.length).toBeLessThan(200);
    expect(screen.getByTestId("cashflow")).not.toHaveAttribute("data-provisional");
    expect(screen.getByTestId("cashflow-out")).toBeInTheDocument();
    await userEvent.setup().click(within(notice).getByRole("button", { name: "Tentar novamente" }));
    expect(retry).toHaveBeenCalledTimes(1);
  });

  it("os botões de semana anunciam a nova semana numa região de status educada, com o mesmo texto do controle", async () => {
    const user = userEvent.setup();
    render(ui());
    const live = screen.getByTestId("cashflow-selection-live");
    expect(live).toHaveAttribute("aria-live", "polite");
    expect(live).toHaveTextContent("");
    await user.click(screen.getByRole("button", { name: "Semana seguinte" }));
    const spoken = screen.getByTestId("cashflow-chart").getAttribute("aria-valuetext")!;
    await waitFor(() => expect(live.textContent).toBe(spoken));
    await user.click(screen.getByRole("button", { name: "Semana anterior" }));
    await waitFor(() => expect(live.textContent).toBe(screen.getByTestId("cashflow-chart").getAttribute("aria-valuetext")));
  });

  it("não repete o anúncio quando é o próprio controle que tem o foco", async () => {
    render(ui());
    const chart = screen.getByTestId("cashflow-chart");
    chart.focus();
    fireEvent.keyDown(chart, { key: "ArrowLeft" });
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 300));
    });
    expect(screen.getByTestId("cashflow-selection-live")).toHaveTextContent("");
  });

  it("a conciliação diz qual lançamento foi tratado como saldo de abertura", () => {
    render(ui());
    expect(screen.getByTestId("cashflow-rec-opening-line")).toHaveTextContent("Transfer from Bank, 12 out");
  });

  it("o primeiro depósito é o saldo de abertura: fica fora das entradas e entra na conciliação", async () => {
    render(ui());
    expect(plain(screen.getByTestId("cashflow-in").textContent!)).toBe("R$ 2.445,15");
    const rec = screen.getByTestId("cashflow-rec");
    expect(rec).toHaveTextContent("Saldo de abertura");
    expect(plain(rec.textContent!)).toContain("+R$ 1.000,00");
    expect(screen.getByTestId("cashflow-help")).toHaveTextContent("o primeiro depósito da conta, que é o saldo de abertura");
  });

  it("o líquido diz em quantos dias foi apurado", () => {
    render(ui());
    expect(screen.getByTestId("cashflow-kpis")).toHaveTextContent("Líquido em 62 dias");
  });

  it("o botão de semana anterior ou seguinte nunca perde o foco ao chegar na ponta", async () => {
    const user = userEvent.setup();
    render(ui());
    const next = screen.getByRole("button", { name: "Semana seguinte" });
    next.focus();
    for (let i = 0; i < 12; i++) await user.keyboard("{Enter}");
    expect(next).toHaveAttribute("aria-disabled", "true");
    expect(next).not.toBeDisabled();
    expect(next).toHaveFocus();
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("7 até 12 dez"));
    const prev = screen.getByRole("button", { name: "Semana anterior" });
    prev.focus();
    for (let i = 0; i < 12; i++) await user.keyboard("{Enter}");
    expect(prev).toHaveAttribute("aria-disabled", "true");
    expect(prev).toHaveFocus();
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("12 a 18 out"));
  });

  it("numa tela estreita desenha todas as semanas, sem paginar, e cada uma continua alcançável", () => {
    widthOf(390);
    render(ui());
    const chart = screen.getByTestId("cashflow-chart");
    expect(chart.querySelectorAll(".cf-net")).toHaveLength(9);
    expect(screen.queryByTestId("cashflow-range")).not.toBeInTheDocument();
    expect(within(screen.getByTestId("cashflow-table")).getAllByRole("row")).toHaveLength(1 + 9);
    fireEvent.keyDown(chart, { key: "Home" });
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("12 a 18 out"));
    expect(chart.querySelectorAll(".cf-xlab[data-selected='true']")).toHaveLength(1);
    fireEvent.keyDown(chart, { key: "End" });
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("7 até 12 dez"));
    expect(chart.querySelectorAll(".cf-xlab[data-selected='true']")).toHaveLength(1);
    const band = Number(chart.querySelector<SVGRectElement>("[data-testid=cashflow-col-0]")!.getAttribute("width"));
    expect(band).toBeLessThan(44);
    expect(band).toBeGreaterThan(28);
    for (let i = 0; i < 9; i++) {
      const rect = screen.getByTestId(`cashflow-col-${i}`);
      fireEvent.pointerDown(chart, { clientX: Number(rect.getAttribute("x")) + band / 2 });
      expect(within(screen.getByTestId("cashflow-table")).getAllByRole("row")[i + 1]).toHaveAttribute("aria-current", "true");
    }
  });

  it("13 semanas em 320 px cabem sem cortar dado: afina os rótulos, nunca as semanas", () => {
    widthOf(288);
    const many: Line[] = [line("2026-09-14T09:00:00Z", 0, { kind: "account-opened" })];
    for (let w = 0; w < 13; w++) many.push(line(new Date(Date.UTC(2026, 8, 15) + w * 7 * 86_400_000).toISOString(), 100 + w), line(new Date(Date.UTC(2026, 8, 16) + w * 7 * 86_400_000).toISOString(), -(50 + w)));
    render(ui({ lines: many, balance: 0 }));
    const chart = screen.getByTestId("cashflow-chart");
    expect(chart.querySelectorAll(".cf-net")).toHaveLength(13);
    expect(chart.querySelectorAll(".cf-xlab:not(.cf-xmonth)").length).toBeLessThan(13);
    expect(chart.querySelectorAll(".cf-xlab[data-selected='true']")).toHaveLength(1);
  });

  it("semana em que entrou o mesmo que saiu empata, com marca neutra e palavra própria", () => {
    const tie: Line[] = [line("2026-12-01T09:00:00Z", 0, { kind: "account-opened" }), line("2026-12-01T09:30:00Z", 500, { reference: "Transfer from Bank" }), line("2026-12-02T10:00:00Z", 80), line("2026-12-03T10:00:00Z", -80)];
    const { container } = render(ui({ lines: tie, balance: 500 }));
    expect(screen.getByTestId("cashflow-state")).toHaveTextContent("Empatou");
    expect(screen.getByTestId("cashflow-state")).toHaveAttribute("data-state", "even");
    expect(container.querySelector(".cf-net[data-net='zero']")).not.toBeNull();
    expect(plain(screen.getByTestId("cashflow-chart").getAttribute("aria-valuetext")!)).toContain("líquido R$ 0,00, empatou.");
    expect(screen.getByTestId("legend-even")).toHaveTextContent("Empatou");
  });

  it("a frase falada põe o estado em minúscula depois da vírgula", () => {
    render(ui());
    expect(plain(screen.getByTestId("cashflow-chart").getAttribute("aria-valuetext")!)).toMatch(/líquido \S+( \S+)?, (sobrou|faltou|empatou)\.$/);
  });

  it("o controle deslizante do gráfico anuncia a semana escolhida e os valores ao receber o foco, e os rótulos do eixo ficam fora da árvore de acessibilidade", () => {
    const { container } = render(ui());
    const chart = screen.getByTestId("cashflow-chart");
    expect(chart).toHaveAttribute("role", "slider");
    expect(chart.getAttribute("aria-label")).toBeTruthy();
    expect(chart.getAttribute("aria-valuetext")).toContain("19 a 25 out");
    expect(chart.getAttribute("aria-valuetext")).toContain("entradas");
    expect(document.getElementById(chart.getAttribute("aria-describedby")!)).toHaveTextContent("Use as setas esquerda e direita");
    for (const el of container.querySelectorAll(".cf-xlab, .cf-ylab, .cf-netlab, .cf-endlab")) expect(el).toHaveAttribute("aria-hidden", "true");
    fireEvent.keyDown(chart, { key: "ArrowLeft" });
    expect(chart.getAttribute("aria-valuetext")).toContain("12 a 18 out");
  });

  it("o eixo vertical escreve a moeda como símbolo pequeno e elevado antes do número, em notação curta", () => {
    render(ui());
    const labels = [...document.querySelectorAll(".cf-ylab:not(.cf-striplab)")].map((e) => (e.textContent ?? "").replace(/\s/g, " "));
    expect(labels[0]).toBe("R$ 0");
    expect(labels.some((l) => /^R\$ \d+( mil)?$/.test(l))).toBe(true);
    const ticks = [...document.querySelectorAll(".cf-ylab:not(.cf-striplab)")];
    for (const tick of ticks) {
      expect(tick.querySelectorAll(".cu")).toHaveLength(1);
      expect(tick.querySelector(".cu")).toHaveTextContent("R$");
      expect(tick.querySelector(".cu")).toHaveAttribute("data-spaced", "true");
    }
  });

  it("movimento só antigo mostra um cartão quieto com o caminho para o razão, e ainda deixa trocar de período", async () => {
    const onShowLedger = vi.fn();
    const old: Line[] = [line("2025-10-01T09:00:00Z", 0, { kind: "account-opened" }), line("2025-10-02T10:00:00Z", 100), line("2025-10-05T10:00:00Z", -20)];
    render(ui({ lines: old, balance: 80, onShowLedger }));
    expect(screen.getByTestId("cashflow-quiet")).toHaveTextContent("Nenhuma entrada ou saída neste período");
    expect(screen.queryByTestId("cashflow-empty")).not.toBeInTheDocument();
    expect(screen.queryByTestId("cashflow-chart")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Mês" })).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Abrir o razão" }));
    expect(onShowLedger).toHaveBeenCalledTimes(1);
  });

  it("a conciliação diz que cobre todo o histórico e conta os lançamentos sem data", async () => {
    render(ui({ lines: [...lines, line("data quebrada", 5)], balance: balance + 5 }));
    expect(screen.getByTestId("cashflow-rec-window")).toHaveTextContent("Todo o histórico, de 12 out a 9 dez.");
    expect(screen.getByTestId("cashflow-rec-undated")).toHaveTextContent("1 lançamento não tem data válida");
    expect(screen.getByTestId("cashflow-rec-state")).toHaveTextContent("Confere com o saldo da conta.");
  });

  it("a ajuda explica que os totais seguem as semanas do gráfico e que o razão conta tudo", () => {
    render(ui());
    expect(screen.getByTestId("cashflow-help")).toHaveTextContent("Os totais cobrem só as semanas ou os meses do gráfico");
    expect(screen.getByTestId("cashflow-help")).toHaveTextContent("A visão Razão conta todos os movimentos");
  });

  it("conta sem movimento mostra o estado vazio, sem gráfico", () => {
    render(ui({ lines: [lines[0]!], balance: 0 }));
    expect(screen.getByTestId("cashflow-empty")).toHaveTextContent("Nenhuma entrada ou saída ainda");
    expect(screen.queryByTestId("cashflow-chart")).not.toBeInTheDocument();
  });

  it("o estado vazio é uma mensagem só e oferece o depósito", async () => {
    const onAddMoney = vi.fn();
    render(ui({ lines: [lines[0]!], balance: 0, onAddMoney }));
    expect(screen.getAllByText(/Nenhuma entrada ou saída/)).toHaveLength(1);
    await userEvent.setup().click(screen.getByRole("button", { name: "Fazer um depósito" }));
    expect(onAddMoney).toHaveBeenCalledTimes(1);
  });

  it("conta que só recebeu o depósito de abertura explica por que ainda não há entrada", () => {
    render(ui({ lines: [lines[0]!, lines[1]!], balance: 1000 }));
    expect(screen.getByTestId("cashflow-empty")).toHaveTextContent("O primeiro depósito da conta é o saldo de abertura");
    expect(screen.queryByTestId("cashflow-chart")).not.toBeInTheDocument();
  });

  it("fala inglês com as datas da região da moeda", () => {
    setLocale("en");
    render(ui({ currency: "GBP" }));
    expect(screen.getByTestId("cashflow-chart")).toHaveAttribute("aria-valuetext", expect.stringContaining("19 to 25 Oct: money in"));
    expect(screen.getByTestId("cashflow-help")).toHaveTextContent("Money in is only money that came from outside");
    expect(screen.getByRole("button", { name: "Week" })).toBeInTheDocument();
  });

  it("quem deixa a aba aberta atravessar a meia-noite vê a janela e a semana em curso avançarem sem recarregar", () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    try {
      vi.setSystemTime(new Date(2026, 11, 13, 23, 58, 0));
      render(ui({ now: undefined }));
      const rowsBefore = within(screen.getByTestId("cashflow-table")).getAllByRole("row").length;
      expect(screen.getByTestId("cashflow-window")).toHaveTextContent("13 dez");
      expect(screen.getByTestId("cashflow-window")).not.toHaveTextContent("14 dez");
      act(() => {
        vi.advanceTimersByTime(3 * 60 * 1000);
      });
      expect(screen.getByTestId("cashflow-window")).toHaveTextContent("14 dez");
      expect(within(screen.getByTestId("cashflow-table")).getAllByRole("row").length).toBe(rowsBefore + 1);
    } finally {
      vi.useRealTimers();
    }
  });

  it("voltar para a aba depois de horas também recalcula o dia", () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    try {
      vi.setSystemTime(new Date(2026, 11, 13, 22, 0, 0));
      render(ui({ now: undefined }));
      expect(screen.getByTestId("cashflow-window")).toHaveTextContent("13 dez");
      vi.setSystemTime(new Date(2026, 11, 15, 9, 0, 0));
      act(() => {
        document.dispatchEvent(new Event("visibilitychange"));
      });
      expect(screen.getByTestId("cashflow-window")).toHaveTextContent("15 dez");
    } finally {
      vi.useRealTimers();
    }
  });

  it("o aviso de lista de contas que falhou é um alerta, para ser falado quando aparece", () => {
    render(ui({ ownAccountIds: undefined, ownFailed: true, onRetryOwn: vi.fn() }));
    expect(screen.getByTestId("cashflow-own-failed")).toHaveAttribute("role", "alert");
  });
});
