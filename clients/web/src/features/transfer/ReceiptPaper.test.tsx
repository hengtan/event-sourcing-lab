import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";
import { setLocale } from "../../lib/i18n";
import { endSession, startSession } from "../../lib/session";
import { compensatedHistory, completedHistory, fakeTransfers, transfer } from "../../test/fakeFlows";
import { profile } from "../../test/sessions";
import { usePrintMoment } from "./ReceiptPaper";
import { barcodeOf } from "./receipt";
import { TransferRun } from "./TransferRun";

const FROM = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
const TO = "7d1e5a90-3c2b-4f6a-8e1d-2a9b4c6d9911";
const stamps = (history: readonly string[]) => history.map((entry, i) => ({ entry, at: `2026-12-09T11:00:0${i + 1}Z` }));
const run = (status: string, history: string[], receiptCode: string | null = "TRF-8kQ2xzAb") =>
  render(
    <TransferRun
      api={fakeTransfers([transfer(status, history, null, "t-1", { steps: stamps(history), receiptCode, fromAccountId: FROM, toAccountId: TO, amount: 150, startedAt: "2026-12-09T11:00:00Z" })]).api}
      id="t-1"
      wait={() => Promise.resolve()}
    />,
  );

afterEach(() => {
  endSession();
  sessionStorage.clear();
  setLocale("pt-BR");
  vi.restoreAllMocks();
});

describe("TransferRun, the receipt to keep", () => {
  it("copies the receipt as plain text, with masked accounts and no full account id", async () => {
    startSession(profile());
    const writeText = vi.fn(async (_text: string) => undefined);
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    run("Completed", completedHistory);
    fireEvent.click(await screen.findByRole("button", { name: "Copiar como texto" }));
    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1));
    const text = writeText.mock.calls[0]![0];
    expect(text).toContain("COMPROVANTE DE TRANSFERÊNCIA");
    expect(text).toMatch(/^De {2,}•••• 4242$/m);
    expect(text).toMatch(/^Código do comprovante {2,}TRF-8kQ2xzAb$/m);
    expect(text).not.toContain(FROM);
    expect(text).not.toContain(TO);
  });

  it("lays the sheet out before it opens the browser's print dialog, and keeps it out of the page otherwise", async () => {
    startSession(profile());
    let sheetWhenPrinted = false;
    const print = vi.spyOn(window, "print").mockImplementation(() => void (sheetWhenPrinted = screen.queryByTestId("receipt-sheet") !== null));
    run("Completed", completedHistory);
    const button = await screen.findByRole("button", { name: "Imprimir ou salvar em PDF" });
    expect(screen.queryByTestId("receipt-sheet")).not.toBeInTheDocument();
    fireEvent.click(button);
    expect(print).toHaveBeenCalledTimes(1);
    expect(sheetWhenPrinted).toBe(true);
    act(() => void window.dispatchEvent(new Event("afterprint")));
    expect(screen.queryByTestId("receipt-sheet")).not.toBeInTheDocument();
  });

  it("lays the sheet out when the reader prints from the browser menu", async () => {
    startSession(profile());
    run("Completed", completedHistory);
    await screen.findByRole("button", { name: "Imprimir ou salvar em PDF" });
    act(() => void window.dispatchEvent(new Event("beforeprint")));
    expect(screen.getByTestId("receipt-sheet")).toBeInTheDocument();
    act(() => void window.dispatchEvent(new Event("afterprint")));
    expect(screen.queryByTestId("receipt-sheet")).not.toBeInTheDocument();
  });

  it("draws the barcode from the receipt code and lays the sheet out for print only", async () => {
    startSession(profile());
    run("Completed", completedHistory);
    await screen.findByRole("button", { name: "Imprimir ou salvar em PDF" });
    act(() => void window.dispatchEvent(new Event("beforeprint")));
    const bars = screen.getAllByTestId("receipt-barcode");
    expect(bars).toHaveLength(2);
    for (const bar of bars) expect(bar.getAttribute("data-widths")).toBe(barcodeOf("TRF-8kQ2xzAb").join(" "));
    expect(screen.getAllByRole("img", { name: "Código de barras do comprovante TRF-8kQ2xzAb" })).toHaveLength(1);
    const sheet = screen.getByTestId("receipt-sheet");
    expect(sheet).toHaveAttribute("aria-hidden", "true");
    expect(within(sheet).getByText("Comprovante de transferência")).toBeInTheDocument();
    expect(within(sheet).getByText("R$ 150,00", { normalizer: (s) => s.replace(/\s/g, " ") })).toBeInTheDocument();
    expect(sheet.textContent).not.toContain(FROM);
    expect(within(sheet).getAllByRole("listitem", { hidden: true })).toHaveLength(3);
  });

  it("files an undone transfer under its operation id, since it has no receipt code", async () => {
    startSession(profile());
    run("Compensated", compensatedHistory, null);
    await screen.findByRole("button", { name: "Imprimir ou salvar em PDF" });
    act(() => void window.dispatchEvent(new Event("beforeprint")));
    const bars = screen.getAllByTestId("receipt-barcode");
    for (const bar of bars) expect(bar.getAttribute("data-widths")).toBe(barcodeOf("t-1").join(" "));
    expect(within(screen.getByTestId("receipt-sheet")).getByText("Não executada")).toBeInTheDocument();
  });

  it("offers nothing to keep while the transfer still runs", async () => {
    startSession(profile());
    run("Running", ["debit-source:done"], null);
    await screen.findByRole("heading", { name: "Em andamento" });
    act(() => void window.dispatchEvent(new Event("beforeprint")));
    expect(screen.queryByRole("button", { name: "Copiar como texto" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Imprimir ou salvar em PDF" })).not.toBeInTheDocument();
    expect(screen.queryByTestId("receipt-sheet")).not.toBeInTheDocument();
  });

  it("names both buttons in English", async () => {
    setLocale("en");
    startSession(profile());
    run("Completed", completedHistory);
    expect(await screen.findByRole("button", { name: "Copy as text" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Print or save as PDF" })).toBeInTheDocument();
    expect(screen.getByRole("img", { name: "Barcode of receipt TRF-8kQ2xzAb" })).toBeInTheDocument();
  });
});

describe("usePrintMoment", () => {
  it("hears the browser print the moment the print button reaches the page, before React's passive effects run", async () => {
    const env = globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean };
    const was = env.IS_REACT_ACT_ENVIRONMENT;
    env.IS_REACT_ACT_ENVIRONMENT = false;
    const host = document.createElement("div");
    document.body.append(host);
    const root = createRoot(host);
    function Probe({ enabled }: { enabled: boolean }) {
      const [at] = usePrintMoment(enabled);
      return (
        <>
          {enabled && <button type="button">print</button>}
          {at && <p data-testid="sheet" />}
        </>
      );
    }
    let printed = false;
    const observer = new MutationObserver(() => {
      if (printed || !host.querySelector("button")) return;
      printed = true;
      window.dispatchEvent(new Event("beforeprint"));
    });
    observer.observe(host, { childList: true, subtree: true });
    const settle = () => new Promise((resolve) => setTimeout(resolve, 20));
    try {
      root.render(<Probe enabled={false} />);
      await settle();
      root.render(<Probe enabled />);
      await settle();
      expect(printed).toBe(true);
      expect(host.querySelector('[data-testid="sheet"]')).not.toBeNull();
    } finally {
      observer.disconnect();
      root.unmount();
      host.remove();
      env.IS_REACT_ACT_ENVIRONMENT = was;
    }
  });
});
