import { afterEach, describe, expect, it } from "vitest";
import { setLocale } from "../../lib/i18n";
import { compensatedHistory, completedHistory, transfer } from "../../test/fakeFlows";
import { barcodeOf, hashOf, RECEIPT_WIDTH, receiptKeyOf, transferText, type ReceiptSource } from "./receipt";

const FROM = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
const TO = "7d1e5a90-3c2b-4f6a-8e1d-2a9b4c6d9911";
const ID = "5f0c2d7e-9a41-4b7c-8f15-3e6d2c1b7a90";
const stamps = (history: readonly string[]) => history.map((entry, i) => ({ entry, at: `2026-12-09T11:00:0${i + 1}Z` }));

function source(status = "Completed", history = completedHistory, receiptCode: string | null = "TRF-8kQ2xzAb"): ReceiptSource {
  return {
    transfer: transfer(status, history, null, ID, { steps: stamps(history), receiptCode, fromAccountId: FROM, toAccountId: TO }),
    amount: 1500.5,
    currency: "BRL",
    from: FROM,
    to: TO,
    startedAt: "2026-12-09T11:00:00Z",
    generatedAt: new Date("2026-12-09T12:00:00Z"),
  };
}

afterEach(() => setLocale("pt-BR"));

describe("barcodeOf", () => {
  it("draws the same bars for the same code, whatever its letter case", () => {
    expect(barcodeOf("TRF-8kQ2xzAb")).toEqual(barcodeOf("trf-8kq2xzab"));
    expect(hashOf("TRF-8kQ2xzAb")).toBe(hashOf("TRF-8kQ2xzAb"));
  });

  it("draws different bars for different codes, framed by the same guards", () => {
    const a = barcodeOf("TRF-8kQ2xzAb");
    const b = barcodeOf("TRF-8kQ2xzAc");
    expect(a).not.toEqual(b);
    expect(a.slice(0, 4)).toEqual([1, 1, 1, 2]);
    expect(a.slice(-4)).toEqual([2, 1, 1, 1]);
    expect(a).toHaveLength(49);
    expect(a.every((w) => w >= 1 && w <= 4)).toBe(true);
  });

  it("files the receipt under its code, and under the operation id when an undone transfer has none", () => {
    expect(receiptKeyOf(source().transfer)).toBe("TRF-8kQ2xzAb");
    expect(receiptKeyOf(source("Compensated", compensatedHistory, null).transfer)).toBe(ID);
  });
});

describe("transferText", () => {
  it("fits every line in the receipt width and ends with one newline", () => {
    const text = transferText(source());
    const lines = text.split("\n");
    expect(text.endsWith("\n")).toBe(true);
    expect(lines.at(-1)).toBe("");
    for (const line of lines) expect(line.length).toBeLessThanOrEqual(RECEIPT_WIDTH);
    for (const line of lines) expect(line).toBe(line.trimEnd());
  });

  it("reads as a receipt in Portuguese, with masked accounts and plain spaces", () => {
    const text = transferText(source());
    expect(text).toBe(
      [
        "                   Meridian",
        "         COMPROVANTE DE TRANSFERÊNCIA",
        "==============================================",
        "Situação               Transferência concluída",
        "Valor                              R$ 1.500,50",
        "De                                   •••• 4242",
        "Para                                 •••• 9911",
        "Data                   9 de dez de 2026, 11:00",
        "Tarifa                              Sem tarifa",
        "Chegada                                Na hora",
        "----------------------------------------------",
        "PASSO A PASSO",
        "Debitar a origem                Feito 11:00:01",
        "Creditar o destino              Feito 11:00:02",
        "Avisar as partes                Feito 11:00:03",
        "----------------------------------------------",
        "Código do comprovante             TRF-8kQ2xzAb",
        "Identificador da operação",
        "          5f0c2d7e-9a41-4b7c-8f15-3e6d2c1b7a90",
        "==============================================",
        "      Gerado em 9 de dez de 2026, 12:00",
        "",
      ].join("\n"),
    );
  });

  it("never carries a full account id nor a ledger account name", () => {
    const text = transferText(source());
    expect(text).not.toContain(FROM);
    expect(text).not.toContain(TO);
    expect(text).not.toMatch(/Depósitos de clientes|Compensação de transferências|2010|2040/);
    expect(text).not.toMatch(/[\u00a0\u202f]/);
  });

  it("speaks English to an English reader and tells what an undone transfer did", () => {
    setLocale("en");
    const text = transferText(source("Compensated", compensatedHistory, null));
    expect(text).toContain("TRANSFER RECEIPT");
    expect(text).toMatch(/^Status {2,}Transfer undone$/m);
    expect(text).toMatch(/^Debit the source\n {9}Undone, after it was done 11:00:03 AM$/m);
    expect(text).toMatch(/^Notify both sides {2,}Not executed$/m);
    expect(text).not.toContain("Receipt code");
    expect(text).toMatch(/^Operation id\n {10}5f0c2d7e-9a41-4b7c-8f15-3e6d2c1b7a90$/m);
    for (const line of text.split("\n")) expect(line.length).toBeLessThanOrEqual(RECEIPT_WIDTH);
  });
});
