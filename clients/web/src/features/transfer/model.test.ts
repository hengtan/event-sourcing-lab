import { describe, expect, it } from "vitest";
import { setLocale } from "../../lib/i18n";
import { logRows } from "./model";

describe("logRows", () => {
  it("keeps every entry of the saga log, in the order it was written", () => {
    const history = ["debit-source:done", "credit-destination:failed", "debit-source:compensated", "compensated"];
    expect(logRows(history).map((r) => r.entry)).toEqual(history);
  });

  it("says in plain words what each entry means", () => {
    const rows = logRows(["debit-source:done", "credit-destination:failed", "debit-source:compensated", "compensated", "notify-participants:compensation_exhausted", "completed"]);
    expect(rows.map((r) => r.label)).toEqual([
      "Debitar a origem: feito",
      "Creditar o destino: falhou",
      "Debitar a origem: desfeito",
      "Fim: o que tinha sido feito foi desfeito",
      "Avisar as partes: não foi possível desfazer",
      "Fim: todas as etapas foram feitas",
    ]);
  });

  it("speaks English too", () => {
    setLocale("en");
    expect(logRows(["debit-source:compensated", "completed"]).map((r) => r.label)).toEqual(["Debit the source: undone", "End: every step was done"]);
  });

  it("shows an entry it does not know as it is, without guessing a meaning", () => {
    const rows = logRows(["reserve-limit:done", "debit-source:parked", "done"]);
    expect(rows.map((r) => r.entry)).toEqual(["reserve-limit:done", "debit-source:parked", "done"]);
    expect(new Set(rows.map((r) => r.label))).toEqual(new Set(["Registro sem descrição"]));
  });

  it("takes the time from the stamp at the same position, and only when it is for the same entry", () => {
    const rows = logRows(["debit-source:done", "credit-destination:done", "completed"], [
      { entry: "debit-source:done", at: "2026-12-09T11:00:01Z" },
      { entry: "something-else", at: "2026-12-09T11:00:02Z" },
      { entry: "completed", at: null },
    ]);
    expect(rows.map((r) => r.at)).toEqual(["2026-12-09T11:00:01Z", undefined, undefined]);
  });

  it("lists the entries even when the server sent no stamps", () => {
    expect(logRows(["debit-source:done"], null)).toEqual([{ entry: "debit-source:done", label: "Debitar a origem: feito", at: undefined }]);
  });
});
