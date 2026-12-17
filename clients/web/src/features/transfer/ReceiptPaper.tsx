import { ClipboardCopy, Printer } from "lucide-react";
import { useCallback, useLayoutEffect, useState } from "react";
import { flushSync } from "react-dom";
import { brand } from "../../brand";
import { t } from "../../lib/i18n";
import { formatMoney } from "../../lib/money";
import { Button, Mark, notify } from "../../ui";
import { dateTimeOf, headline } from "./model";
import { barcodeOf, receiptFacts, receiptKeyOf, receiptSteps, transferText, type ReceiptSource } from "./receipt";

export function Barcode({ code, className }: { code: string; className?: string }) {
  const widths = barcodeOf(code);
  const total = widths.reduce((sum, w) => sum + w, 0);
  let x = 0;
  const bars = widths.map((w, i) => {
    const at = x;
    x += w;
    return i % 2 === 0 ? <rect key={i} x={at} y={0} width={w} height={1} /> : null;
  });
  return (
    <svg className={className ?? "barcode"} viewBox={`0 0 ${total} 1`} preserveAspectRatio="none" role="img" aria-label={t("transfer.barcode", { code })} data-testid="receipt-barcode" data-widths={widths.join(" ")}>
      <g fill="currentColor">{bars}</g>
    </svg>
  );
}

/**
 * The moment the reader asked to print, or undefined when nothing is being printed. The sheet exists only between the
 * browser's beforeprint and afterprint, so the page a screen reader walks never holds a second copy of the receipt.
 * Print from the button and print from the browser menu go through the same events; the button also renders the
 * sheet synchronously before it opens the dialog. The listeners go up in a layout effect, in the same commit that puts the
 * print button on the page: a passive effect runs a moment later, and a print started in that gap would get no sheet.
 */
export function usePrintMoment(enabled: boolean): [Date | undefined, () => void] {
  const [at, setAt] = useState<Date>();
  useLayoutEffect(() => {
    if (!enabled) return;
    const before = () => flushSync(() => setAt(new Date()));
    const after = () => setAt(undefined);
    window.addEventListener("beforeprint", before);
    window.addEventListener("afterprint", after);
    return () => {
      window.removeEventListener("beforeprint", before);
      window.removeEventListener("afterprint", after);
    };
  }, [enabled]);
  const print = useCallback(() => {
    flushSync(() => setAt(new Date()));
    window.print();
  }, []);
  return [enabled ? at : undefined, print];
}

/**
 * The receipt laid out for one A4 page. It is rendered only while printing, stays hidden on screen and is the only thing the print stylesheet shows,
 * so printing or saving as PDF gives the receipt and not the console around it.
 */
export function ReceiptSheet(source: ReceiptSource) {
  const { transfer, amount, currency, generatedAt } = source;
  const facts = receiptFacts(source).filter((fact) => fact.key !== "status" && fact.key !== "amount");
  const steps = receiptSteps(source);
  return (
    <article className="sheet" aria-hidden="true" data-testid="receipt-sheet">
      <header className="sheet-top">
        <div className="sheet-brand">
          <Mark size={30} />
          <p className="sheet-bank">{brand.name}</p>
        </div>
        <div className="sheet-title">
          <p className="sheet-kicker">{t("transfer.sheetTitle")}</p>
          <p className="sheet-muted">{t("transfer.generated", { when: dateTimeOf(generatedAt.toISOString(), currency) })}</p>
        </div>
      </header>
      <section className="sheet-hero">
        <div>
          <p className="sheet-label">{transfer.status === "Completed" ? t("transfer.valueSent") : t("transfer.valueSending")}</p>
          {amount !== undefined && amount !== null && <p className="sheet-big">{formatMoney(amount, currency)}</p>}
          <p className="sheet-state" data-status={transfer.status}>{headline(transfer.status)}</p>
        </div>
        <dl className="sheet-facts">
          {facts.map((fact) => (
            <div key={fact.key}><dt>{fact.term}</dt><dd>{fact.value}</dd></div>
          ))}
        </dl>
      </section>
      <section className="sheet-block">
        <h3>{t("transfer.stepByStep")}</h3>
        <ol className="sheet-steps">
          {steps.map((step) => (
            <li key={step.label}>
              <span>{step.label}</span>
              <span className="sheet-muted">{step.status}</span>
              <span className="sheet-time">{step.at ?? ""}</span>
            </li>
          ))}
        </ol>
      </section>
      <section className="sheet-verify">
        <h3>{t("transfer.verify")}</h3>
        <Barcode code={receiptKeyOf(transfer)} className="sheet-barcode" />
        <dl className="sheet-ids">
          {transfer.receiptCode && <div><dt>{t("transfer.receiptCode")}</dt><dd>{transfer.receiptCode}</dd></div>}
          <div><dt>{t("transfer.operationId")}</dt><dd>{transfer.transferId}</dd></div>
        </dl>
        <p className="sheet-note">{t("transfer.sheetNote")}</p>
      </section>
      <footer className="sheet-foot">
        <span>{brand.name}</span>
        <span>{transfer.transferId}</span>
      </footer>
    </article>
  );
}

export function ReceiptTools({ source, onPrint }: { source: () => ReceiptSource; onPrint: () => void }) {
  async function copy() {
    try {
      await navigator.clipboard.writeText(transferText(source()));
      notify(t("transfer.textCopied"));
    } catch {
      notify(t("common.copyFailed"));
    }
  }
  return (
    <div className="receipt-tools">
      <Button size="sm" block icon={ClipboardCopy} onClick={() => void copy()} data-testid="receipt-copy-text">{t("transfer.copyText")}</Button>
      <Button size="sm" block icon={Printer} onClick={onPrint} data-testid="receipt-print">{t("transfer.print")}</Button>
    </div>
  );
}
