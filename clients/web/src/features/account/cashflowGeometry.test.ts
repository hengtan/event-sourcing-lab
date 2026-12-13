import { describe, expect, it } from "vitest";
import { COLLISION_OFFSET, niceTicks, planAxis, planTicks, separateMarkers } from "./cashflowGeometry";

describe("niceTicks", () => {
  it("usa no máximo quatro faixas e cobre o maior valor", () => {
    expect(niceTicks(233_515)).toEqual([0, 100_000, 200_000, 300_000]);
    expect(niceTicks(250_000)).toEqual([0, 100_000, 200_000, 300_000]);
    expect(niceTicks(1_000_000)).toEqual([0, 500_000, 1_000_000]);
  });

  it("funciona para contas pequenas e para zero", () => {
    expect(niceTicks(2_050)).toEqual([0, 1_000, 2_000, 3_000]);
    expect(niceTicks(0)).toEqual([0, 100]);
  });

  it("o último marco nunca fica abaixo do valor", () => {
    for (const cents of [1, 99, 100, 101, 12_345, 987_654_321, 9_999_999_999_99]) {
      const ticks = niceTicks(cents);
      expect(ticks[ticks.length - 1]!).toBeGreaterThanOrEqual(cents);
      expect(ticks.length).toBeLessThanOrEqual(6);
    }
  });
});

describe("separateMarkers", () => {
  it("não mexe quando os pontos já estão a 12 pixels ou mais um do outro", () => {
    expect(separateMarkers(100, 50, 40, 70)).toEqual({ inY: 40, outY: 70, moved: false });
    expect(separateMarkers(100, 50, 40, 52)).toEqual({ inY: 40, outY: 52, moved: false });
  });

  it("afasta para 12 pixels, 6 para cada lado do meio, quando os pontos ficam mais perto que isso, entrada em cima", () => {
    const r = separateMarkers(1005, 1000, 99, 100);
    expect(r.moved).toBe(true);
    expect(Math.abs(r.inY - r.outY)).toBe(COLLISION_OFFSET * 2);
    expect((r.inY + r.outY) / 2).toBeCloseTo(99.5, 9);
    expect(r.inY).toBeLessThan(r.outY);
  });

  it("deixa a maior por cima mesmo quando é a saída", () => {
    const r = separateMarkers(990, 1000, 100, 100);
    expect(r.outY).toBeLessThan(r.inY);
  });

  it("empate exato também afasta", () => {
    expect(separateMarkers(500, 500, 80, 80).moved).toBe(true);
  });

  it("a 11 pixels já é colisão e a 12 já não é, então o vão mínimo é sempre 12", () => {
    expect(separateMarkers(980, 1000, 10, 21).moved).toBe(true);
    expect(separateMarkers(980, 1000, 10, 22).moved).toBe(false);
    for (const gap of [0, 1, 3, 5.5, 11.99, 12, 20]) {
      const r = separateMarkers(10, 9, 50, 50 + gap);
      expect(Math.abs(r.inY - r.outY)).toBeGreaterThanOrEqual(COLLISION_OFFSET * 2 - 1e-9);
    }
  });
});

describe("planTicks", () => {
  const xs = Array.from({ length: 9 }, (_, i) => 60 + i * 31);
  const widths = xs.map(() => 14);

  it("sempre mostra o rótulo da semana escolhida, esteja onde estiver", () => {
    for (let sel = 0; sel < 9; sel++) expect(planTicks(xs, widths, sel, 6)[sel]).toBe(true);
  });

  it("não deixa dois rótulos se tocarem", () => {
    const wide = xs.map(() => 34);
    for (let sel = 0; sel < 9; sel++) {
      const shown = planTicks(xs, wide, sel, 8);
      const picked = xs.filter((_, i) => shown[i]);
      for (let i = 1; i < picked.length; i++) expect(picked[i]! - picked[i - 1]!).toBeGreaterThanOrEqual(34 + 8 - 1e-9);
    }
  });

  it("prefere o último ponto, alinhado ao fim", () => {
    expect(planTicks(xs, xs.map(() => 34), 0, 8)[8]).toBe(true);
  });

  it("mostra todos quando cabem", () => {
    expect(planTicks(xs, widths, 3, 4).every(Boolean)).toBe(true);
  });
});

describe("planAxis", () => {
  const nine = Array.from({ length: 9 }, (_, i) => 45 + i * 22);
  const widths = nine.map((_, i) => (i === 0 || i === 8 ? 30.5 : 13));
  const bareWidths = nine.map(() => 13);
  const picked = (shown: readonly boolean[]) => shown.map((v, i) => (v ? i : -1)).filter((i) => i >= 0);

  it("mantém o escolhido, o primeiro e o último rótulo, onde quer que o escolhido esteja, nove semanas a 22 pixels de faixa", () => {
    for (let sel = 0; sel < 9; sel++) {
      const { shown } = planAxis(nine, widths, sel, 5, bareWidths);
      expect(shown[sel]).toBe(true);
      expect(shown[0]).toBe(true);
      expect(shown[8]).toBe(true);
    }
  });

  it("ao afinar, deixa folga maior ao lado do escolhido, mas nunca tira o primeiro nem o último, e com tudo cabendo mostra todos", () => {
    const xs = Array.from({ length: 13 }, (_, i) => 20 + i * 16);
    const w = xs.map(() => 13);
    for (const sel of [3, 6, 9]) {
      const roomy = planAxis(xs, w, sel, 5, w, 18).shown;
      expect(roomy[sel]).toBe(true);
      expect(roomy[0]).toBe(true);
      expect(roomy[12]).toBe(true);
      for (let i = 1; i < 12; i++) if (i !== sel && roomy[i]) expect(Math.abs(xs[i]! - xs[sel]!) - 13).toBeGreaterThanOrEqual(18);
    }
    const wide = Array.from({ length: 9 }, (_, i) => 20 + i * 20);
    expect(planAxis(wide, wide.map(() => 13), 4, 5, undefined, 18).shown.every(Boolean)).toBe(true);
  });

  it("tira rótulos do meio em passo regular ancorado no último, e nunca o primeiro", () => {
    const tight = Array.from({ length: 9 }, (_, i) => 45 + i * 14);
    expect(picked(planAxis(tight, widths, 8, 5, bareWidths).shown)).toEqual([0, 2, 4, 6, 8]);
  });

  it("mostra todos os nove quando cabem, encurtando só as pontas se for preciso", () => {
    const { shown, bare } = planAxis(nine, widths, 4, 5, bareWidths);
    expect(shown.every(Boolean)).toBe(true);
    expect(bare[4]).toBe(false);
  });

  it("com treze semanas o passo é regular de trás para a frente e o último continua rotulado, sem asterisco se for preciso", () => {
    const xs = Array.from({ length: 13 }, (_, i) => 40 + i * 12);
    const w = xs.map((_, i) => (i === 0 || i === 12 ? 30.5 : 13));
    const { shown, bare } = planAxis(xs, w, 10, 5, xs.map(() => 13));
    expect(picked(shown)).toEqual([0, 2, 4, 6, 8, 10, 12]);
    expect(bare[12]).toBe(true);
    expect(bare[0]).toBe(true);
  });

  it("encurta o primeiro rótulo (sem asterisco) quando só assim ele cabe ao lado do escolhido", () => {
    const plan = planAxis([30, 52, 82], [30, 13, 13], 1, 5, [13, 13, 13]);
    expect(plan.shown).toEqual([true, true, true]);
    expect(plan.bare).toEqual([true, false, false]);
  });

  it("não encurta quando o rótulo inteiro já cabe", () => {
    const xs = Array.from({ length: 5 }, (_, i) => 40 + i * 80);
    expect(planAxis(xs, xs.map(() => 30), 2, 5, xs.map(() => 13)).bare.every((b) => !b)).toBe(true);
  });

  it("sem espaço nenhum, o escolhido vence o último e o último vence o primeiro", () => {
    const xs = [10, 20, 30];
    const { shown } = planAxis(xs, [30, 30, 30], 1, 5, [30, 30, 30]);
    expect(shown).toEqual([false, true, false]);
  });
});
